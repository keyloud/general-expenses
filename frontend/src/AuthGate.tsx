import { useEffect, useState, type FormEvent, type ReactNode } from 'react';
import { ApiError, requestJson } from './api';
import { UserRound } from 'lucide-react';
import { Actions } from './ui';
import { BrowserJoinPage, routeTelegramInvite, sharedInviteToken, telegramLoginError } from './Invitations';
import { NotificationPermissionProvider, type WriteAccess } from './NotificationPermission';
import { botUrl } from './telegramBot';
import { EmailSignIn } from './EmailSignIn';
import s from './App.module.css';

type User = { id: string; name: string; username: string | null; isLocal: boolean; isGuest: boolean; telegramNotifications: boolean; canSelectForOthers: boolean;
  writeAccess: WriteAccess; startParam: string | null };
declare global {
  interface Window {
    Telegram?: { WebApp: {
      initData: string; ready(): void; expand(): void;
      isVersionAtLeast?(version: string): boolean;
      requestWriteAccess?(callback: (allowed: boolean) => void): void;
      showConfirm?(message: string, callback: (confirmed: boolean) => void): void;
      openTelegramLink?(url: string): void;
      shareMessage?(id: string, callback: (sent: boolean) => void): void;
    } };
  }
}

// StrictMode повторно запускает effects в разработке. Один общий Promise не даёт
// отправить два входа одновременно; cookie хранит браузер, а не localStorage.
let initialLogin: Promise<User> | undefined;
const adminModeKey = 'porovnu.admin-mode-user';

function saveAdminMode(userId: string | null) {
  try {
    if (userId === null) window.sessionStorage.removeItem(adminModeKey);
    else window.sessionStorage.setItem(adminModeKey, userId);
  } catch { /* Режим доступен и в WebView без хранилища. */ }
}

async function enter(): Promise<User> {
  const telegram = window.Telegram?.WebApp;
  telegram?.ready();
  if (!telegram?.initData) return requestJson<User>('/auth/me');
  telegram.expand();
  // После перезагрузки initData может быть старше пяти минут, но сессия ещё жива.
  // Этот ID служит только для сравнения; право доступа по-прежнему даёт серверная cookie.
  let expectedId: string | undefined;
  try { expectedId = String(JSON.parse(new URLSearchParams(telegram.initData).get('user') ?? '{}').id); }
  catch { /* Неверные данные далее отклонит сервер. */ }
  try {
    const existing = await requestJson<User>('/auth/me');
    if (!existing.isLocal && existing.id === expectedId) {
      try { return await requestJson<User>('/auth/telegram-context', 'POST', { initData: telegram.initData }); }
      catch { return existing; } // Даже просроченный параметр запуска не отзывает рабочую cookie.
    }
  } catch (cause) {
    if (!(cause instanceof ApiError) || cause.status !== 401) throw cause;
  }
  return requestJson<User>('/auth/telegram', 'POST', { initData: telegram.initData });
}
export function AuthGate({ children }: { children: (user: User, adminMode: boolean) => ReactNode }) {
  const [user, setUser] = useState<User | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(telegramLoginError);
  const [key, setKey] = useState('');
  const [busy, setBusy] = useState(false);
  const [adminModeUser, setAdminModeUser] = useState(() => {
    try { return window.sessionStorage.getItem(adminModeKey); }
    catch { return null; }
  });
  const adminMode = Boolean(user?.canSelectForOthers && adminModeUser === user.id);
  const inTelegram = Boolean(window.Telegram?.WebApp.initData);
  const localDevelopment = import.meta.env.DEV;
  useEffect(() => {
    const viewport = window.visualViewport;
    if (!viewport) return;
    const update = () => {
      // iOS может менять только видимую высоту при открытии клавиатуры.
      document.documentElement.style.setProperty('--visible-height', viewport.scale === 1 ? `${viewport.height}px` : '100dvh');
    };
    update();
    viewport.addEventListener('resize', update);
    return () => {
      viewport.removeEventListener('resize', update);
      document.documentElement.style.removeProperty('--visible-height');
    };
  }, []);
  useEffect(() => {
    let active = true;
    if (!inTelegram) routeTelegramInvite(null);
    initialLogin ??= enter();
    initialLogin.then(value => {
      if (!active) return;
      routeTelegramInvite(value.startParam);
      setUser(value);
    }).catch(cause => {
      if (active && (inTelegram || !(cause instanceof ApiError) || cause.status !== 401))
        setError(cause instanceof ApiError ? cause.message : 'Не удалось связаться с сервером.');
    }).finally(() => { if (active) setLoading(false); });
    const expired = () => {
      setUser(null);
      setAdminModeUser(null);
      saveAdminMode(null);
      setError('Сессия закончилась. Войдите снова.');
    };
    window.addEventListener('session-expired', expired);
    return () => { active = false; window.removeEventListener('session-expired', expired); };
  }, [inTelegram]);

  async function localLogin(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    setBusy(true); setError('');
    try { setUser(await requestJson<User>('/auth/local', 'POST', { key: key.trim() })); setKey(''); }
    catch (cause) { setError(cause instanceof ApiError ? cause.message : 'Не удалось связаться с сервером.'); }
    finally { setBusy(false); }
  }
  async function logout() {
    setBusy(true); setError('');
    try {
      await requestJson('/auth/logout', 'POST');
      setUser(null);
      setAdminModeUser(null);
      saveAdminMode(null);
      initialLogin = undefined;
    }
    catch { setError('Не удалось выйти. Попробуйте ещё раз.'); }
    finally { setBusy(false); }
  }
  if (user) return <>
    <header className={s.header}>
      <a className={s.brand} href="#/" aria-label="Поровну — мои счета">
        <img src="/brand/icon.png" alt="" width={38} height={38} />
        <img src="/brand/wordmark.png" alt="" width={102} height={34} />
      </a>
      <Actions label="Аккаунт" trigger={<UserRound />}>{() => <>
        <small>{user.name}{user.isLocal ? ' · локальный аккаунт' : ''}</small>
        {user.canSelectForOthers && <button type="button" role="switch" aria-checked={adminMode} disabled={busy}
          onClick={() => {
            const next = adminMode ? null : user.id;
            setAdminModeUser(next);
            saveAdminMode(next);
          }}><span className={s.grow}>Режим администратора</span><span aria-hidden="true">{adminMode ? 'Вкл.' : 'Выкл.'}</span></button>}
        <button disabled={busy} type="button" onClick={logout}>Выйти</button>
      </>}</Actions></header>
    {error && <p className={s.errorBox} role="alert">{error}</p>}
    <NotificationPermissionProvider key={user.id} userId={user.id} access={user.writeAccess} local={!user.telegramNotifications}>
      {children(user, adminMode)}
    </NotificationPermissionProvider>
  </>;
  const join = window.location.hash.startsWith('#/join/') ? window.location.hash.slice(7) : '';
  if (!loading && !inTelegram && sharedInviteToken.test(join)) return <BrowserJoinPage key={join} token={join} />;
  return <main className={s.page}>
    <a className={s.brand} href="#/">
      <img src="/brand/logo.png" alt="Поровну" width={180} height={60} />
    </a>
    <section className={s.loginCard} aria-labelledby="login-title">
      <h1 id="login-title">Вход в «Поровну»</h1>
      {loading ? <p role="status">Проверяем вход…</p> : <>
        {inTelegram ? <><p>Для повторного входа закройте Mini App и откройте его заново.</p>
          <button className={s.addButton} onClick={() => window.location.reload()}>Повторить подключение</button></> :
          <><EmailSignIn onSignedIn={setUser} />
            <a className={s.backLink} href="/api/auth/telegram-web">Войти через Telegram</a>
            <a className={s.backLink} href={botUrl} target="_blank" rel="noreferrer">Открыть в боте ↗</a>
            {localDevelopment && <details className={s.localLogin}><summary>Локальная разработка</summary>
              <form onSubmit={localLogin}>
                <label htmlFor="local-key">Ключ локального входа</label>
                <input id="local-key" type="password" autoComplete="off" required maxLength={256}
                  value={key} onChange={event => setKey(event.target.value)} disabled={busy}/>
                <p>Ключ находится в файле .local/development-login.key в папке проекта.</p>
                <button className={s.addButton} disabled={busy}>{busy ? 'Входим…' : 'Войти локально'}</button>
              </form>
            </details>}</>}
        {error && <p className={s.errorBox} role="alert">{error}</p>}
      </>}
    </section>
  </main>;
}
