import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { useAuth } from './auth'
import { LivePool } from './live/LivePool'
import { Shell } from './components/Shell'
import { Login } from './pages/Login'
import { Cameras } from './pages/Cameras'
import { Camera } from './pages/Camera'
import { Grid } from './pages/Grid'
import { Discovery } from './pages/Discovery'
import { Users } from './pages/Users'
import { RequireManage, Settings, SettingsIndex } from './pages/Settings'
import { Recordings } from './pages/Recordings'
import { Snapshots } from './pages/Snapshots'
import { Groups } from './pages/Groups'
import { System } from './pages/System'

// The whole app is client-routed: navigating between these never reloads the
// page, and — crucially — live tiles are not torn down on route changes: the
// <video> elements live in <LivePool/>, which sits outside the router and
// therefore survives every navigation. The .NET host serves index.html for any
// of these paths (fallback).
export function App() {
  const { loading, defaultPage } = useAuth()

  if (loading) return <div className="spin" style={{ padding: 40 }} />

  return (
    <>
    <LivePool />
    <Routes>
      <Route path="/login" element={<LoginRoute />} />
      <Route element={<ProtectedShell />}>
        <Route index element={<Navigate to={defaultPage} replace />} />
        <Route path="/cameras" element={<Cameras />} />
        <Route path="/camera/:id" element={<Camera />} />
        <Route path="/grid" element={<Grid />} />
        <Route path="/recordings" element={<Recordings />} />
        <Route path="/snapshots" element={<Snapshots />} />
        <Route
          path="/discovery"
          element={
            <RequireManage>
              <Discovery />
            </RequireManage>
          }
        />
        {/* Configuration lives under /settings; the old flat paths still
            resolve so existing links and bookmarks don't break. */}
        <Route path="/settings" element={<Settings />}>
          <Route index element={<SettingsIndex />} />
          <Route path="groups" element={<Groups />} />
          <Route
            path="users"
            element={
              <RequireManage>
                <Users />
              </RequireManage>
            }
          />
          <Route path="system" element={<System />} />
        </Route>
        <Route path="/groups" element={<Navigate to="/settings/groups" replace />} />
        <Route path="/users" element={<Navigate to="/settings/users" replace />} />
        <Route path="/system" element={<Navigate to="/settings/system" replace />} />
        <Route path="*" element={<Navigate to={defaultPage} replace />} />
      </Route>
    </Routes>
    </>
  )
}

function LoginRoute() {
  const { user, defaultPage } = useAuth()
  const location = useLocation()
  if (!user) return <Login />

  const from = (location.state as { from?: unknown } | null)?.from
  const target =
    typeof from === 'string' &&
    from.startsWith('/') &&
    !from.startsWith('//') &&
    from !== '/' &&
    !from.startsWith('/login')
      ? from
      : defaultPage

  return <Navigate to={target} replace />
}

function ProtectedShell() {
  const { user } = useAuth()
  const location = useLocation()
  if (user) return <Shell />

  const preserve = location.pathname !== '/' && location.pathname !== '/login'
  return (
    <Navigate
      to="/login"
      state={preserve ? { from: location.pathname + location.search } : null}
      replace
    />
  )
}
