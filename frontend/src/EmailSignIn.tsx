import { useState, type FormEvent } from 'react';
import { requestJson } from './api';
import s from './App.module.css';

export function EmailSignIn<T>({ onSignedIn }: { onSignedIn: (user: T) => void | Promise<void> }) {
  const [email, setEmail] = useState('');
  const [code, setCode] = useState('');
  const [sent, setSent] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setError('');
    try {
      if (sent) await onSignedIn(await requestJson<T>('/auth/email/verify', 'POST', { email, code }));
      else {
        await requestJson('/auth/email/send', 'POST', { email });
        setSent(true);
      }
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : 'Не удалось связаться с сервером.');
    } finally { setBusy(false); }
  }

  return <form className={s.fields} onSubmit={submit}>
    {sent ? <>
      <label>Код из письма<input autoComplete="one-time-code" inputMode="numeric" pattern="[0-9]{6}" maxLength={6}
        required value={code} disabled={busy} onChange={event => setCode(event.target.value)} /></label>
      <small>Письмо отправлено на {email}</small>
      <button className={s.link} type="button" disabled={busy} onClick={() => {
        setSent(false); setCode(''); setError('');
      }}>Отправить новый код или изменить почту</button>
    </> : <label>Электронная почта<input type="email" autoComplete="email" maxLength={254} required
      value={email} disabled={busy} onChange={event => setEmail(event.target.value)} /></label>}
    <button className={s.primary} disabled={busy}>{sent ? 'Подтвердить код' : 'Получить код'}</button>
    {error && <p className={s.errorBox} role="alert">{error}</p>}
  </form>;
}
