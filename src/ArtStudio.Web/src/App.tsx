import { BrowserRouter, NavLink, Route, Routes, useLocation } from 'react-router-dom'
import { api } from './api'
import { ArchivePage } from './archive/ArchivePage'
import { DraftsPage } from './drafts/DraftsPage'
import { DesktopNotifications } from './live/desktopNotifications'
import { SettingsPage } from './settings/SettingsPage'
import { useStudioEvents } from './live/studioHub'
import { useLoad } from './live/useLoad'
import { NewSetPage } from './newset/NewSetPage'
import { NewVideoPage } from './newset/NewVideoPage'
import { isDraftReady } from './paging/listFilters'
import { PostPage } from './post/PostPage'
import { PublishedPage } from './post/PublishedPage'
import { StashedPage } from './post/StashedPage'
import { QueuePage } from './queue/QueuePage'
import { pendingCounts } from './queue/queueSections'
import { MakeVideoPage } from './sets/MakeVideoPage'
import { SetDetailPage } from './sets/SetDetailPage'
import { SetsPage } from './sets/SetsPage'
import { shareHeight } from './shareHeight'
import { StatsPage } from './stats/StatsPage'

const shareTopBarHeight = shareHeight('--top-bar-height')

function NewSetRoute() {
  const location = useLocation()
  if (new URLSearchParams(location.search).get('mode') === 'video') return <NewVideoPage />
  return <NewSetPage key={location.search} />
}

interface StageNavLinkProps {
  stage: 'published' | 'archived'
  to: string
  label: string
}

/** A nav link with the number of sets in its stage; queueing a draft or finishing a job can move sets between stages. */
function StageNavLink({ stage, to, label }: StageNavLinkProps) {
  const sets = useLoad(() => api.sets(stage))
  useStudioEvents(['SetUpdated', 'SetDeleted', 'JobUpdated'], sets.reload)
  const count = sets.data?.length ?? 0

  return (
    <NavLink to={to}>
      {label}
      {count > 0 && <span className="nav-count">{count}</span>}
    </NavLink>
  )
}

function DraftsNavLink() {
  const drafts = useLoad(() => api.sets('draft'))
  useStudioEvents(['SetUpdated', 'SetDeleted', 'JobUpdated'], drafts.reload)
  const ready = drafts.data?.filter(isDraftReady).length ?? 0
  const failed = drafts.data?.filter((draft) => draft.promptGeneration.state === 'Failed').length ?? 0

  return (
    <NavLink to="/drafts">
      Drafts
      {ready > 0 && (
        <span className="nav-count ready" title={`${ready} ready to queue`}>
          {ready}
        </span>
      )}
      {failed > 0 && (
        <span className="nav-count failed" title={`${failed} failed to generate a prompt`}>
          {failed}
        </span>
      )}
    </NavLink>
  )
}

function SetsNavLink() {
  const sets = useLoad(() => api.sets('working'))
  useStudioEvents(['SetUpdated', 'SetDeleted', 'JobUpdated'], sets.reload)
  const idle = sets.data?.filter((set) => !set.hasActiveJob) ?? []
  const unpicked = idle.filter((set) => set.pickedCount === 0).length
  const generating = (sets.data?.length ?? 0) - idle.length
  const picked = idle.length - unpicked

  return (
    <NavLink to="/sets">
      Sets
      {unpicked > 0 && (
        <span className="nav-count pending" title={`${unpicked} without picks and not generating`}>
          {unpicked}
        </span>
      )}
      {generating > 0 && (
        <span className="nav-count" title={`${generating} generating or queued`}>
          {generating}
        </span>
      )}
      {picked > 0 && (
        <span className="nav-count ready" title={`${picked} with picks and not generating`}>
          {picked}
        </span>
      )}
    </NavLink>
  )
}

function PostNavLink() {
  const sets = useLoad(() => api.sets('ready'))
  useStudioEvents(['SetUpdated', 'SetDeleted', 'JobUpdated'], sets.reload)
  const toUpload = sets.data?.filter((set) => !set.stashed).length ?? 0

  return (
    <NavLink to="/post">
      Postable
      {toUpload > 0 && (
        <span className="nav-count" title={`${toUpload} to upload to the Stash`}>
          {toUpload}
        </span>
      )}
    </NavLink>
  )
}

function StashedNavLink() {
  const sets = useLoad(() => api.sets('ready'))
  useStudioEvents(['SetUpdated', 'SetDeleted', 'JobUpdated'], sets.reload)
  const stashed = sets.data?.filter((set) => set.stashed).length ?? 0

  return (
    <NavLink to="/stashed">
      Stashed
      {stashed > 0 && (
        <span className="nav-count ready" title={`${stashed} in the Stash, ready to publish`}>
          {stashed}
        </span>
      )}
    </NavLink>
  )
}

function QueueNavLink() {
  const queue = useLoad(api.queue)
  useStudioEvents(['JobUpdated', 'QueueStateChanged', 'SetDeleted'], queue.reload)
  const prompts = useLoad(api.promptQueue)
  useStudioEvents(['SetUpdated', 'SetDeleted'], prompts.reload)
  const pendingPrompts = prompts.data?.length ?? 0
  const pending = queue.data ? pendingCounts(queue.data) : { Image: 0, Video: 0 }
  const failed = queue.data?.active.some((job) => job.status === 'Failed') ?? false
  const imagesPaused = queue.data?.imagesPaused ?? false
  const videosPaused = queue.data?.videosPaused ?? false
  const promptsPaused = queue.data?.promptsPaused ?? false

  return (
    <NavLink to="/queue">
      Queue
      {pendingPrompts > 0 && (
        <span
          className={promptsPaused ? 'nav-count paused' : 'nav-count'}
          title={`${pendingPrompts} ${pendingPrompts === 1 ? 'prompt' : 'prompts'} waiting for or running on the vision model${promptsPaused ? ', paused' : ''}`}
        >
          {pendingPrompts} p
        </span>
      )}
      {pending.Image > 0 && (
        <span
          className={imagesPaused ? 'nav-count paused' : 'nav-count'}
          title={`${pending.Image} ${pending.Image === 1 ? 'image' : 'images'} queued or rendering${imagesPaused ? ', paused' : ''}`}
        >
          {pending.Image} i
        </span>
      )}
      {pending.Video > 0 && (
        <span
          className={videosPaused ? 'nav-count paused' : 'nav-count'}
          title={`${pending.Video} ${pending.Video === 1 ? 'video' : 'videos'} queued or rendering${videosPaused ? ', paused' : ''}`}
        >
          {pending.Video} v
        </span>
      )}
      {failed && <span className="nav-count failed">!</span>}
    </NavLink>
  )
}

export default function App() {
  return (
    <BrowserRouter>
      <header className="top-bar" ref={shareTopBarHeight}>
        <h1>Art Studio</h1>
        <nav>
          <QueueNavLink />
          <NavLink to="/" end>
            New
          </NavLink>
          <DraftsNavLink />
          <SetsNavLink />
          <PostNavLink />
          <StashedNavLink />
          <StageNavLink stage="published" to="/published" label="Published" />
          <StageNavLink stage="archived" to="/archive" label="Archived" />
          <NavLink to="/stats">Stats</NavLink>
          <NavLink to="/settings">Settings</NavLink>
        </nav>
      </header>
      <DesktopNotifications />
      <main>
        <Routes>
          <Route path="/" element={<NewSetRoute />} />
          <Route path="/drafts" element={<DraftsPage />} />
          <Route path="/queue" element={<QueuePage />} />
          <Route path="/sets" element={<SetsPage />} />
          <Route path="/sets/:id" element={<SetDetailPage />} />
          <Route path="/sets/:id/video" element={<MakeVideoPage />} />
          <Route path="/post" element={<PostPage />} />
          <Route path="/stashed" element={<StashedPage />} />
          <Route path="/published" element={<PublishedPage />} />
          <Route path="/archive" element={<ArchivePage />} />
          <Route path="/stats" element={<StatsPage />} />
          <Route path="/settings" element={<SettingsPage />} />
        </Routes>
      </main>
    </BrowserRouter>
  )
}
