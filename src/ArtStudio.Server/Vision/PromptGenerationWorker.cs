using ArtStudio.Server.Api;
using ArtStudio.Server.Data;
using ArtStudio.Server.Domain;
using ArtStudio.Server.Generation;
using ArtStudio.Server.Hubs;
using Microsoft.EntityFrameworkCore;

namespace ArtStudio.Server.Vision;

public sealed class PromptGenerationWorker(
    IServiceScopeFactory scopeFactory,
    PromptGenerationQueue queue,
    VisionClient visionClient,
    VisionApiKey apiKey,
    VisionInstruction instruction,
    StudioNotifier notifier,
    TimeProvider clock,
    ILogger<PromptGenerationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RequeueInterruptedAsync(stoppingToken);
        queue.Wake();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await queue.WaitForWakeAsync(stoppingToken);
                await DrainAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Prompt generation loop failed");
            }
        }
    }

    private async Task RequeueInterruptedAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<StudioDbContext>().PromptSets
            .Where(s => s.PromptGeneration == PromptGenerationState.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(set => set.PromptGeneration, PromptGenerationState.Queued), ct);
    }

    private async Task DrainAsync(CancellationToken stoppingToken)
    {
        while (await NextQueuedDraftAsync(stoppingToken) is { } setId)
            await GenerateAsync(setId, stoppingToken);
    }

    private async Task<int?> NextQueuedDraftAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        var settings = await SettingsStore.LoadAsync(db, scope.ServiceProvider.GetRequiredService<AppPaths>(), ct);
        if (settings.PromptQueuePaused)
            return null;
        return await db.PromptSets
            .Where(s => s.PromptGeneration == PromptGenerationState.Queued)
            .OrderBy(s => s.PromptQueuePosition)
            .ThenBy(s => s.Id)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync(ct);
    }

    private async Task GenerateAsync(int setId, CancellationToken stoppingToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        // Registered before the set shows as running, so a cancel right after the state change is never missed.
        var runToken = queue.BeginRun(setId, stoppingToken);
        var startedAt = clock.GetUtcNow();
        var kind = PromptGenerationKind.Generate;
        try
        {
            var claimed = await db.PromptSets
                .Where(s => s.Id == setId && s.PromptGeneration == PromptGenerationState.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(set => set.PromptGeneration, PromptGenerationState.Running)
                    .SetProperty(set => set.PromptGenerationStartedAt, startedAt)
                    .SetProperty(set => set.PromptGenerationFinishedAt, (DateTimeOffset?)null)
                    .SetProperty(set => set.PromptGenerationError, (string?)null), stoppingToken);
            if (claimed == 0)
                return;
            await notifier.SetUpdated(setId);

            var set = await db.PromptSets.AsNoTracking().SingleAsync(s => s.Id == setId, runToken);
            kind = PromptGenerationDto.From(set).Kind;
            var key = await apiKey.GetAsync(runToken)
                ?? throw new UserFacingException("Set the vision API key in Settings.");
            var (answer, prompt) = set is { ModifyInstructions: { } instructions, ModifyBasePrompt: { } basePrompt }
                ? await ModifyAsync(key, basePrompt, set.ModifyParagraphIndex, set.ModifySection, instructions, runToken)
                : await DescribeSourceImageAsync(key, set.SourceImagePath, set.VisionContext, runToken);
            var finishedAt = clock.GetUtcNow();
            var finished = await FinishRunningAsync(db, setId, s => s
                .SetProperty(set => set.GeneratedPrompt, prompt)
                .SetProperty(set => set.Prompt, prompt)
                .SetProperty(set => set.PromptGeneration, PromptGenerationState.Done)
                .SetProperty(set => set.PromptGenerationFinishedAt, finishedAt)
                .SetProperty(set => set.PromptGenerationTruncated, answer.Truncated));
            if (finished)
            {
                await RecordRunAsync(db, new PromptRun { PromptSetId = setId, Kind = kind, StartedAt = startedAt, FinishedAt = finishedAt, Succeeded = true });
                await QueueImagesAsync(scope.ServiceProvider.GetRequiredService<SetService>(), setId);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Prompt generation for set {SetId} was cancelled", setId);
        }
        catch (Exception ex)
        {
            if (ex is not (VisionException or UserFacingException))
                logger.LogError(ex, "Prompt generation for set {SetId} failed", setId);
            var finishedAt = clock.GetUtcNow();
            var failed = await FinishRunningAsync(db, setId, s => s
                .SetProperty(set => set.PromptGeneration, PromptGenerationState.Failed)
                .SetProperty(set => set.PromptGenerationFinishedAt, finishedAt)
                .SetProperty(set => set.PromptGenerationError, ex.Message));
            if (failed)
                await RecordRunAsync(db, new PromptRun { PromptSetId = setId, Kind = kind, StartedAt = startedAt, FinishedAt = finishedAt, Succeeded = false });
        }
        finally
        {
            queue.EndRun(setId);
        }
    }

    private async Task<(VisionAnswer Answer, string Prompt)> DescribeSourceImageAsync(
        string key, string? imagePath, string? context, CancellationToken ct)
    {
        if (imagePath is null || !File.Exists(imagePath))
            throw new UserFacingException("The draft's image file is missing.");

        var image = await File.ReadAllBytesAsync(imagePath, ct);
        var answer = await visionClient.DescribeAsync(
            key, image, ImageStore.ContentTypeFor(imagePath), instruction.For(context), ct);
        var prompt = PromptCleaner.Clean(answer.Text);
        var paragraphs = PromptModifier.Paragraphs(prompt).Count;
        if (paragraphs < SettingCompositionAndStyle)
            throw new UserFacingException(
                $"The vision model returned only {paragraphs} of at least {SettingCompositionAndStyle} paragraphs (setting, composition and style).");
        return (answer, prompt);
    }

    private const int SettingCompositionAndStyle = 3;

    private async Task<(VisionAnswer Answer, string Prompt)> ModifyAsync(
        string key, string basePrompt, int? paragraphIndex, string? section, string instructions, CancellationToken ct)
    {
        var answer = await visionClient.CompleteWithoutThinkingAsync(
            key, PromptModifier.BuildInstruction(basePrompt, paragraphIndex, section, instructions), ct);
        return (answer, PromptModifier.Apply(basePrompt, paragraphIndex, answer.Text));
    }

    private static async Task RecordRunAsync(StudioDbContext db, PromptRun run)
    {
        db.PromptRuns.Add(run);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task QueueImagesAsync(SetService setService, int setId)
    {
        try
        {
            await setService.QueueImagesAfterPromptAsync(setId, CancellationToken.None);
        }
        catch (UserFacingException ex)
        {
            logger.LogWarning("Set {SetId} got its prompt, but its images could not be queued: {Reason}", setId, ex.Message);
        }
    }

    /// <summary>Applies the setters unless the run was cancelled meanwhile; returns whether it did.</summary>
    private async Task<bool> FinishRunningAsync(
        StudioDbContext db,
        int setId,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<PromptSet>> setters)
    {
        var updated = await db.PromptSets
            .Where(s => s.Id == setId && s.PromptGeneration == PromptGenerationState.Running)
            .ExecuteUpdateAsync(setters, CancellationToken.None);
        await notifier.SetUpdated(setId);
        return updated > 0;
    }
}
