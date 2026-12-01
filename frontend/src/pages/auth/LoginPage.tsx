import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import loginOuterBg from '../../assets/login-outer-bg.jpg'
import { authenticate } from '../../services/authService'
import type { Session } from '../../types/auth.types'
import './auth.css'

export function LoginPage({ onLogin }: { onLogin: (session: Session) => void }) {
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [visible, setVisible] = useState(false)
  const [helpOpen, setHelpOpen] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const controller = useRef<AbortController | null>(null)
  const sending = useRef(false)
  const errorBox = useRef<HTMLDivElement>(null)

  useEffect(() => () => controller.current?.abort(), [])

  async function signIn(loginName: string, loginPassword: string) {
    if (sending.current) return
    sending.current = true
    const request = new AbortController()
    controller.current = request
    setBusy(true)
    setError('')

    try {
      const session = await authenticate(loginName.trim(), loginPassword, request.signal)
      if (!request.signal.aborted) {
        onLogin(session)
      }
    } catch (cause) {
      if (!request.signal.aborted) {
        setError(cause instanceof Error ? cause.message : 'Tài khoản hoặc mật khẩu không chính xác.')
        requestAnimationFrame(() => errorBox.current?.focus())
      }
    } finally {
      if (!request.signal.aborted) {
        sending.current = false
        setBusy(false)
      }
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!username.trim() || !password.trim()) {
      setError('Vui lòng nhập đầy đủ tên đăng nhập và mật khẩu.')
      requestAnimationFrame(() => errorBox.current?.focus())
      return
    }
    void signIn(username, password)
  }

  return (
    <main
      className="auth-canvas"
      style={{
        backgroundImage: `linear-gradient(135deg, rgba(248, 250, 252, 0.35), rgba(226, 232, 240, 0.45)), url(${loginOuterBg})`,
      }}
    >
      <div className="auth-shell">
        <span className="auth-orb auth-orb-top" aria-hidden="true" />
        <span className="auth-orb auth-orb-bottom" aria-hidden="true" />

        <section className="auth-welcome" aria-label="Giới thiệu Smart Office">
          <div className="auth-brand">
            <img src="/app-icon.png" alt="" width={48} height={48} className="auth-brand-icon" />
            <div>
              <span className="auth-brand-title">Smart Office</span>
              <span className="auth-brand-subtitle">AIoT Workspace</span>
            </div>
          </div>
          <div className="auth-welcome-copy">
            <h2>Quản trị thông minh.<br />An toàn chủ động.</h2>
            <p className="auth-welcome-headline">Nền tảng AIoT cho doanh nghiệp</p>
            <p className="auth-welcome-desc">
              Tự động hóa điểm danh qua camera, cập nhật sơ đồ chỗ ngồi trực tiếp và bảo vệ văn phòng ngoài giờ.
            </p>
          </div>
        </section>

        <section className="auth-card" aria-labelledby="login-title">
          <div className="auth-card-head">
            <h1 id="login-title">Đăng nhập</h1>
            <p className="auth-form-subtitle">
              Nhập tài khoản được cấp để truy cập không gian làm việc.
            </p>
          </div>

          <form className="auth-form" onSubmit={submit} aria-busy={busy} noValidate>
            <div className="auth-field">
              <label className="auth-sr-label" htmlFor="login-username">Tên đăng nhập</label>
              <div className="auth-input-wrapper">
                <span className="auth-input-icon" aria-hidden="true">
                  <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
                    <path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2" />
                    <circle cx="12" cy="7" r="4" />
                  </svg>
                </span>
                <input
                  id="login-username"
                  name="username"
                  type="text"
                  autoComplete="username"
                  placeholder="Tên đăng nhập"
                  required
                  value={username}
                  disabled={busy}
                  onChange={event => setUsername(event.target.value)}
                />
              </div>
            </div>

            <div className="auth-field">
              <label className="auth-sr-label" htmlFor="login-password">Mật khẩu</label>
              <div className="auth-input-wrapper">
                <span className="auth-input-icon" aria-hidden="true">
                  <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
                    <rect x="3" y="11" width="18" height="11" rx="2" ry="2" />
                    <path d="M7 11V7a5 5 0 0 1 10 0v4" />
                  </svg>
                </span>
                <input
                  id="login-password"
                  name="password"
                  type={visible ? 'text' : 'password'}
                  autoComplete="current-password"
                  placeholder="Mật khẩu"
                  required
                  value={password}
                  disabled={busy}
                  onChange={event => setPassword(event.target.value)}
                />
                <button
                  className="auth-toggle-password"
                  type="button"
                  aria-label={visible ? 'Ẩn mật khẩu' : 'Hiện mật khẩu'}
                  aria-pressed={visible}
                  disabled={busy}
                  onClick={() => setVisible(v => !v)}
                >
                  {visible ? (
                    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                      <path d="M17.94 17.94A10.07 10.07 0 0 1 12 20c-7 0-11-8-11-8a18.45 18.45 0 0 1 5.06-5.94M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19m-6.72-1.07a3 3 0 1 1-4.24-4.24" />
                      <line x1="1" y1="1" x2="23" y2="23" />
                    </svg>
                  ) : (
                    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                      <path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z" />
                      <circle cx="12" cy="12" r="3" />
                    </svg>
                  )}
                </button>
              </div>
            </div>

            <div className="auth-options-row">
              <button
                type="button"
                className="auth-link-btn"
                aria-expanded={helpOpen}
                aria-controls="password-reset-help"
                onClick={() => setHelpOpen(open => !open)}
              >
                Quên mật khẩu?
              </button>
            </div>

            {helpOpen && (
              <p id="password-reset-help" className="auth-help-note" role="status">
                Liên hệ Quản trị viên hệ thống hoặc bộ phận Kỹ thuật để được cấp lại mật khẩu truy cập.
              </p>
            )}

            {error && (
              <div className="auth-error-alert" role="alert" tabIndex={-1} ref={errorBox}>
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                  <circle cx="12" cy="12" r="10" />
                  <line x1="12" y1="8" x2="12" y2="12" />
                  <line x1="12" y1="16" x2="12.01" y2="16" />
                </svg>
                <span>{error}</span>
              </div>
            )}

            <button className="auth-submit-btn" type="submit" disabled={busy}>
              {busy ? (
                <>
                  <span className="auth-spinner" aria-hidden="true" />
                  <span>Đang xác thực...</span>
                </>
              ) : (
                <span>Đăng nhập</span>
              )}
            </button>

            <p className="auth-card-note">
              Tài khoản được cấp bởi Quản trị viên · © 2026 Smart Office
            </p>
          </form>
        </section>
      </div>
    </main>
  )
}
