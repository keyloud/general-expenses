import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { requestJson } from './api';
import s from './App.module.css';

export type WriteAccess = 'unknown' | 'allowed' | 'unavailable';
const botLink = 'https://t.me/porovnu_expenses_bot';
const notice = 'Персональный итог не придёт в Telegram, пока вы не разрешите отправку сообщений.';
const PermissionContext = createContext<{
  beforeAction: () => Promise<boolean>;
  showNotice: boolean;
  supported: boolean;
  open: () => void;
} | null>(null);

export function useNotificationPermission() {
  const context = useContext(PermissionContext);
  if (!context) throw new Error('NotificationPermissionProvider is missing');
  return context;
}

export function NotificationPermissionProvider({ userId, access, local, children }: {
  userId: string; access: WriteAccess; local: boolean; children: ReactNode;
}) {
  const storageKey = 'porovnu-notification-prompt:' + userId;
  const [serverAccess, setServerAccess] = useState(access);
  const [localGrant, setLocalGrant] = useState(false);
  const [deferred, setDeferred] = useState(() => {
    try { return localStorage.getItem(storageKey) === '1'; }
    catch { return false; }
  });
  const [shown, setShown] = useState(false);
  const proceed = useRef<((allowedToContinue: boolean) => void) | null>(null);
  const app = window.Telegram?.WebApp;
  const supported = Boolean(app?.initData && typeof app.requestWriteAccess === 'function' &&
    app.isVersionAtLeast?.('6.9') !== false);
  const allowed = serverAccess === 'allowed' || localGrant;

  const refresh = useCallback(async (signal?: AbortSignal) => {
    try {
      const current = await requestJson<{ id: string; writeAccess: WriteAccess }>('/auth/me', 'GET', undefined, signal);
      if (current.id !== userId || signal?.aborted) return;
      setServerAccess(current.writeAccess);
      return current.writeAccess;
    } catch { /* Сведения обновятся при следующем открытии или возврате в приложение. */ }
  }, [userId]);

  useEffect(() => {
    if (local) return;
    const controller = new AbortController();
    const onVisible = () => { if (!document.hidden) void refresh(controller.signal); };
    window.addEventListener('focus', onVisible);
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      window.removeEventListener('focus', onVisible);
      document.removeEventListener('visibilitychange', onVisible);
      controller.abort();
    };
  }, [local, refresh]);

  useEffect(() => {
    if (!localGrant) return;
    const controller = new AbortController();
    const sync = async () => {
      if (await refresh(controller.signal) === 'allowed') setLocalGrant(false);
    };
    // Bot API сообщает о разрешении отдельным событием. Callback нужен только интерфейсу.
    void sync();
    const retry = window.setInterval(() => void sync(), 2500);
    const deadline = window.setTimeout(() => setLocalGrant(false), 20_000);
    return () => {
      controller.abort();
      window.clearInterval(retry);
      window.clearTimeout(deadline);
    };
  }, [localGrant, refresh]);

  useEffect(() => {
    const cancel = () => {
      proceed.current?.(false);
      proceed.current = null;
    };
    const navigate = () => { cancel(); setShown(false); };
    window.addEventListener('hashchange', navigate);
    return () => { window.removeEventListener('hashchange', navigate); cancel(); };
  }, []);

  function finish(granted: boolean) {
    setShown(false);
    setDeferred(true);
    try { localStorage.setItem(storageKey, '1'); }
    catch { /* Помним выбор в рамках открытого приложения. */ }
    if (granted) setLocalGrant(true);
    const resolve = proceed.current;
    proceed.current = null;
    resolve?.(true);
  }

  async function beforeAction() {
    if (local || allowed || deferred || !supported) return true;
    if (await refresh() === 'allowed') return true;
    if (proceed.current) return false;
    return new Promise<boolean>(resolve => {
      proceed.current = resolve;
      setShown(true);
    });
  }

  return <PermissionContext.Provider value={{
    beforeAction, showNotice: !local && !allowed, supported, open: () => setShown(true),
  }}>
    {children}
    {shown && <PermissionSheet onResult={finish} />}
  </PermissionContext.Provider>;
}

function PermissionSheet({ onResult }: { onResult: (granted: boolean) => void }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const timer = useRef<number | undefined>(undefined);
  const responded = useRef(false);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    const element = dialog.current!;
    element.showModal();
    return () => {
      window.clearTimeout(timer.current);
      element.close();
    };
  }, []);
  function finish(granted: boolean) {
    if (responded.current || !dialog.current?.open) return;
    responded.current = true;
    onResult(granted);
  }
  function askTelegram() {
    const app = window.Telegram?.WebApp;
    if (!app?.requestWriteAccess || busy) return;
    setBusy(true);
    timer.current = window.setTimeout(() => finish(false), 60_000);
    try { app.requestWriteAccess(finish); }
    catch { finish(false); }
  }
  return <dialog ref={dialog} className={s.permissionSheet}
    aria-labelledby="notification-title" aria-describedby="notification-description"
    onCancel={event => { event.preventDefault(); finish(false); }}>
    <img className={s.permissionLogo} src="/brand/logo.png" width={120} height={40} alt="Поровну" />
    <h2 id="notification-title">Ваш личный чек всегда под рукой</h2>
    <p id="notification-description">Разрешите Поровну отправлять сообщения, чтобы после распределения счёта получить свои позиции, итоговую сумму и реквизиты для перевода.</p>
    <div className={s.permissionActions}>
      <button className={s.primary} type="button" disabled={busy} onClick={askTelegram}>Разрешить уведомления</button>
      <button className={s.secondary} type="button" onClick={() => finish(false)}>Не сейчас</button>
    </div>
    <p className={s.permissionPhrase}>Вместе вкуснее. Поровну проще.</p>
  </dialog>;
}

export function NotificationPermissionNotice() {
  const { showNotice, supported, open } = useNotificationPermission();
  if (!showNotice) return null;
  return <aside className={s.permissionNotice} aria-label="Уведомления Telegram">
    <p role="status">{notice}</p>
    {supported ? <button className={s.link} type="button" onClick={open}>Включить уведомления</button>
      : <a className={s.link} href={botLink} onClick={event => {
        const app = window.Telegram?.WebApp;
        if (app?.openTelegramLink) { event.preventDefault(); app.openTelegramLink(botLink); }
      }}>Открыть чат с ботом</a>}
  </aside>;
}
