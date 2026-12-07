import { useEffect, useRef, useState, type FormEvent } from 'react';
import { ApiError, requestJson } from './api';
import { Link2, Plus } from 'lucide-react';
import { ScreenTitle } from './ui';
import { useNotificationPermission } from './NotificationPermission';
import s from './App.module.css';

const botUrl = 'https://t.me/porovnu_expenses_bot';
const legacyStart = /^invite_([a-f0-9]{48})$/;
export const sharedInviteToken = /^(?:[A-Za-z0-9_-]{32}|[a-f0-9]{48})$/;

function invitationPath(value: string) {
  const legacy = legacyStart.exec(value);
  if (legacy) return '/invite/' + legacy[1];
  if (value.startsWith('join_') && sharedInviteToken.test(value.slice(5))) return '/join/' + value.slice(5);
  return null;
}

export function routeTelegramInvite(startParam: string | null) {
  if (window.location.hash.startsWith('#/')) return;
  // SDK уже прочитал параметры запуска. Переносим приглашение в наш hash-маршрут.
  const url = new URL(window.location.href);
  // Telegram использует фрагмент для initData; кнопку из чата маршрутизируем по query.
  const signedInvitation = invitationPath(startParam ?? '');
  const receipt = url.searchParams.get('receipt');
  const join = url.searchParams.get('join');
  const receiptPath = receipt && /^[a-zA-Z0-9-]+$/.test(receipt) ? '/receipts/' + receipt : null;
  const path = signedInvitation ?? receiptPath ?? (join ? invitationPath('join_' + join) : null);
  if (path) {
    url.searchParams.delete('receipt');
    url.searchParams.delete('join');
    url.searchParams.delete('tgWebAppStartParam');
    url.hash = path;
    window.history.replaceState(null, '', url);
  }
}

function message(cause: unknown) {
  return cause instanceof Error ? cause.message : 'Не удалось связаться с сервером.';
}

export function IssueInvite({ receiptId }: { receiptId: string }) {
  const [token, setToken] = useState('');
  const [showLink, setShowLink] = useState(false);
  const link = token ? botUrl + '?startapp=join_' + token : '';
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('');
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const app = window.Telegram?.WebApp;
  const nativeShare = Boolean(app?.initData && app.shareMessage && app.isVersionAtLeast?.('8.0') !== false);

  async function invite(rotate = false) {
    if (active.current && !active.current.signal.aborted) return;
    const controller = new AbortController();
    const { signal } = controller;
    active.current = controller;
    setBusy(true); setStatus('');
    try {
      const { token: code } = await requestJson<{ token: string }>(
        '/receipts/' + encodeURIComponent(receiptId) + '/invite' + (rotate ? '/rotate' : ''),
        'POST', rotate ? { token } : undefined, signal);
      setToken(code);
      if (rotate) {
        setStatus('Ссылка обновлена. Предыдущая больше не действует.');
      } else if (nativeShare && app?.shareMessage) {
        const prepared = await requestJson<{ id: string }>('/invitations/shared/share', 'POST', { token: code }, signal);
        if (signal.aborted) return;
        const sent = await new Promise<boolean>(resolve => app.shareMessage!(prepared.id, resolve));
        if (!signal.aborted) setStatus(sent ? 'Приглашение отправлено.' : 'Отправка отменена.');
      } else {
        setShowLink(true);
      }
    } catch (cause) {
      if (!signal.aborted) {
        setStatus(message(cause));
        setShowLink(true);
      }
    } finally {
      if (!signal.aborted) { active.current = null; setBusy(false); }
    }
  }
  function confirmRotation() {
    const warning = 'Заменить общую ссылку? Участники останутся в счёте, а прежняя ссылка перестанет действовать.';
    if (app?.initData && app.showConfirm && app.isVersionAtLeast?.('6.2') !== false) {
      app.showConfirm(warning, confirmed => { if (confirmed) void invite(true); });
    } else if (window.confirm(warning)) {
      void invite(true);
    }
  }
  return <div className={s.stack}>
    <button className={s.addButton} type="button" disabled={busy} onClick={() => void invite()}>
      <Plus /> {busy ? 'Готовим приглашение…' : 'Пригласить участников счёта'}
    </button>
    {link && <details className={s.invitation} open={showLink} onToggle={event => {
      if (event.currentTarget.open !== showLink) setShowLink(event.currentTarget.open);
    }}>
      <summary>Общая ссылка</summary>
      <label>Ссылка на счёт<input value={link} readOnly onFocus={e => e.target.select()} /></label>
      <button className={s.link} type="button" disabled={busy} onClick={confirmRotation}>Заменить ссылку</button>
    </details>}
    {status && <p role="status">{status}</p>}
  </div>;
}

export function PasteInvite() {
  const [value, setValue] = useState('');
  const [error, setError] = useState('');
  return <details className={s.invitation}><summary className={s.link}><Link2 /> Присоединиться по приглашению</summary>
    <form onSubmit={e => {
      e.preventDefault();
      let path;
      try {
        const url = new URL(value.trim());
        if (url.origin + url.pathname === botUrl) path = invitationPath(url.searchParams.get('start') ?? url.searchParams.get('startapp') ?? '');
      } catch { /* Показать подсказку под полем. */ }
      if (path) window.location.hash = path;
      else setError('Вставьте полную ссылку, полученную от владельца.');
    }}>
      <label>Ссылка на приглашение<input required value={value} onChange={e => setValue(e.target.value)} /></label>
      <button className={s.addButton}>Открыть приглашение</button>{error && <p role="alert">{error}</p>}
    </form></details>;
}

export function JoinPage({ token }: { token: string }) {
  const { beforeAction } = useNotificationPermission();
  const [info, setInfo] = useState<{title: string; participantName: string} | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    const abort = new AbortController();
    requestJson<{title: string; participantName: string}>('/invitations/preview', 'POST', {token}, abort.signal)
      .then(setInfo).catch(cause => { if (!abort.signal.aborted) setError(message(cause)); });
    return () => abort.abort();
  }, [token]);
  async function accept() {
    if (busy) return;
    setBusy(true); setError('');
    try {
      if (!await beforeAction()) return;
      const { receiptId } = await requestJson<{receiptId: string}>('/invitations/accept', 'POST', {token});
      window.location.replace('#/receipts/' + encodeURIComponent(receiptId));
    } catch (cause) { setError(message(cause)); }
    finally { setBusy(false); }
  }
  return <main className={s.page}>
    <ScreenTitle title={info?.title ?? 'Приглашение'} onBack={() => { window.location.hash = '/'; }} />
    <section className={s.loginCard}>
      {info && <><p>Вы сможете отмечать свои блюда и видеть суммы всех участников.</p>
        <button className={s.addButton} disabled={busy} onClick={accept}>Присоединиться как {info.participantName}</button></>}
      {!info && !error && <p role="status">Загружаем приглашение…</p>}
      {error && <p role="alert">{error}</p>}
    </section></main>;
}

type SharedInvitation = { title: string; ownerName: string; suggestedName: string; joinedReceiptId: string | null;
  localParticipants?: { id: string; name: string }[] };
type NameCheck = { name: string; available: boolean } | { name: string; error: string };
const duplicateName = 'Участник с таким именем уже есть. Укажите другое имя';

export function SharedJoinPage({ token }: { token: string }) {
  const { beforeAction } = useNotificationPermission();
  const [info, setInfo] = useState<SharedInvitation | null>(null);
  const [name, setName] = useState('');
  const [nameCheck, setNameCheck] = useState<NameCheck | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [retryCheck, setRetryCheck] = useState(0);
  const [localSeat, setLocalSeat] = useState('');
  const [refreshPreview, setRefreshPreview] = useState(0);
  const joining = useRef(false);
  const localParticipants = info?.localParticipants ?? [];
  const candidate = localSeat ? undefined : name.trim() || info?.suggestedName;
  const check = nameCheck?.name === name ? nameCheck : null;
  const duplicate = check !== null && 'available' in check && !check.available;
  const checkError = check && 'error' in check ? check.error : '';
  const mayJoin = localSeat ? localParticipants.some(person => person.id === localSeat)
    : Boolean(candidate && check && 'available' in check && check.available);

  useEffect(() => {
    const abort = new AbortController();
    requestJson<SharedInvitation>('/invitations/shared/preview', 'POST', { token }, abort.signal).then(result => {
      if (abort.signal.aborted) return;
      if (result.joinedReceiptId) window.location.replace('#/receipts/' + encodeURIComponent(result.joinedReceiptId));
      else setInfo(result);
    }).catch(cause => { if (!abort.signal.aborted) setError(message(cause)); });
    return () => abort.abort();
  }, [token, refreshPreview]);

  useEffect(() => {
    if (!candidate) return;
    const abort = new AbortController();
    const timer = window.setTimeout(async () => {
      try {
        const result = await requestJson<{ available: boolean }>(
          '/invitations/shared/name', 'POST', { token, name }, abort.signal);
        if (!abort.signal.aborted) setNameCheck({ name, available: result.available });
      } catch (cause) {
        if (!abort.signal.aborted) setNameCheck({ name, error: message(cause) });
      }
    }, 350);
    return () => { abort.abort(); window.clearTimeout(timer); };
  }, [candidate, name, retryCheck, token]);

  async function accept(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (joining.current || !mayJoin) return;
    joining.current = true;
    setBusy(true);
    setError('');
    try {
      if (!await beforeAction()) return;
      const { receiptId } = await requestJson<{ receiptId: string }>(
        '/invitations/shared/accept', 'POST', localSeat ? { token, localParticipantId: localSeat } : { token, name });
      window.location.replace('#/receipts/' + encodeURIComponent(receiptId));
    } catch (cause) {
      if (cause instanceof ApiError && cause.code === 'PARTICIPANT_NAME_ALREADY_EXISTS')
        setNameCheck({ name, available: false });
      else {
        setError(message(cause));
        if (cause instanceof ApiError && cause.code === 'LOCAL_PARTICIPANT_UNAVAILABLE') {
          setLocalSeat('');
          setRefreshPreview(value => value + 1);
        }
      }
    } finally { joining.current = false; setBusy(false); }
  }

  return <main className={s.page}>
    <ScreenTitle title="Присоединиться к счёту" onBack={() => { window.location.hash = '/'; }} />
    {info ? <form className={`${s.paper} ${s.fields} ${s.newReceiptCard}`} onSubmit={accept}>
      <div className={s.stack}><h2>{info.title}</h2><small>Создатель · {info.ownerName}</small></div>
      {localParticipants.length > 0 && <label>Место в счёте
        <select value={localSeat} disabled={busy} onChange={event => {
          setLocalSeat(event.target.value);
          setError('');
        }}>
          <option value="">Присоединиться под своим именем</option>
          {localParticipants.map(person => <option key={person.id} value={person.id}>{person.name}</option>)}
        </select>
      </label>}
      {localSeat ? <small>Позиции, которые владелец назначил этому месту, сохранятся.</small> : <>
        <label>Ваше имя
          <input value={name} maxLength={100} disabled={busy} required={!info.suggestedName}
            placeholder={info.suggestedName || 'Ваше имя'} aria-invalid={duplicate || Boolean(checkError)}
            aria-describedby="join-name-help join-name-status" onChange={event => {
              setName(event.target.value);
              setNameCheck(null);
              setError('');
            }} />
        </label>
        <small id="join-name-help">Под этим именем вас увидят другие участники</small>
        <small id="join-name-status" role="status" className={duplicate || checkError ? s.error : undefined}>
          {duplicate ? duplicateName :
            checkError || (candidate && !check ? 'Проверяем имя…' :
              info.suggestedName && 'Если оставить поле пустым, используем ' + info.suggestedName + '.')}
        </small>
        {checkError && <button className={s.link} type="button" onClick={() => {
            setNameCheck(null);
            setRetryCheck(value => value + 1);
          }}>Повторить проверку</button>}
      </>}
      <button className={s.primary} type="submit" disabled={busy || !mayJoin}>
        {busy ? 'Присоединяемся…' : localSeat ? 'Занять место' : 'Присоединиться'}
      </button>
    </form> : !error && <p role="status">Загружаем приглашение…</p>}
    {error && <p className={s.errorBox} role="alert">{error}</p>}
  </main>;
}
