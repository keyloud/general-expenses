import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Plus, Trash2, Wallet } from 'lucide-react';
import { ApiError, deleteReceipt, requestJson, type Receipt, type ReceiptSummary } from './api';
import { PasteInvite } from './Invitations';
import { BankSelect } from './BankSelect';
import { formatPaymentPhone, normalizePaymentPhone } from './paymentPhone';
import { Actions, IconButton, RefreshButton, ScreenTitle } from './ui';
import { money } from './receipt';
import { ReceiptMeta, ReceiptStamp } from './ReceiptPaper';
import { CategoryPicker, CategoryTag, type ReceiptCategory } from './ReceiptCategories';
import { useNotificationPermission } from './NotificationPermission';
import s from './App.module.css';

export function ReceiptsPage({ guest = false }: { guest?: boolean }) {
  const [receipts, setReceipts] = useState<ReceiptSummary[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [refresh, setRefresh] = useState(0);
  const [selected, setSelected] = useState<ReceiptSummary | null>(null);
  const [notice, setNotice] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError('');
    requestJson<ReceiptSummary[]>('/receipts', 'GET', undefined, controller.signal)
      .then(data => { if (!controller.signal.aborted) setReceipts(data); })
      .catch(() => { if (!controller.signal.aborted) setError('Не удалось загрузить счета.'); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [refresh]);
  const reload = () => setRefresh(n => n + 1);
  return <main className={s.page}>
    <ScreenTitle title="Мои счета" action={<RefreshButton label="Обновить список" busy={loading} onClick={reload} />} />
    {!guest && <a className={s.primary} href="#/new"><Plus /> Создать счёт</a>}
    {loading && !receipts.length && <p role="status">Загружаем счета…</p>}
    {error && <div className={s.errorBox} role="alert">{error} <button className={s.link} onClick={reload}>Повторить</button></div>}
    {!loading && !error && !receipts.length && <p className={s.empty}>У вас пока нет счетов</p>}
    {notice && <p role="status">{notice}</p>}
    {!!receipts.length && <div className={s.ticketList}>{receipts.map(receipt =>
      <article key={receipt.instanceId} className={`${s.paper} ${s.ticket}`} data-actions={receipt.canDelete}>
        <a className={s.receiptLink} href={`#/receipts/${encodeURIComponent(receipt.id)}`}>
          <ReceiptMeta id={receipt.id} createdAt={receipt.createdAt} />
          <div className={s.ticketTitle}><h2>{receipt.title}</h2><CategoryTag value={receipt.category} />
            <div><small>Участников: {receipt.participantCount}</small></div></div>
          <div className={s.paperTotal}><strong className={s.money}>{money(receipt.total)}</strong>
            <ReceiptStamp paid={receipt.isPaid} /></div>
        </a>
        {receipt.canDelete && <div className={s.ticketActions}>
          <Actions label={`Действия счёта «${receipt.title}»`}>{close =>
            <button type="button" disabled={loading} className={s.danger} onClick={() => {
              close(); setNotice(''); setSelected(receipt);
            }}><Trash2 /> Удалить счёт</button>}</Actions>
        </div>}
      </article>)}</div>}
    <PasteInvite />
    {selected && <DeleteReceiptDialog receipt={selected} onCancel={() => setSelected(null)}
      onDeleted={() => {
        setReceipts(rows => rows.filter(r => r.id !== selected.id));
        setNotice(`Счёт «${selected.title}» удалён.`);
        setSelected(null);
      }}
      onRefresh={message => { setSelected(null); setNotice(message); reload(); }} />}
  </main>;
}

function DeleteReceiptDialog({ receipt, onCancel, onDeleted, onRefresh }: {
  receipt: ReceiptSummary; onCancel: () => void; onDeleted: () => void; onRefresh: (message: string) => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    const element = dialog.current!;
    element.showModal();
    return () => element.close();
  }, []);
  async function confirm() {
    setBusy(true); setError('');
    try {
      await deleteReceipt(receipt);
      onDeleted();
    } catch (cause) {
      if (cause instanceof ApiError && (cause.status === 404 || cause.status === 409)) {
        onRefresh(cause.status === 409 ? cause.message : 'Счёт больше недоступен.');
      } else {
        setError('Не удалось подтвердить удаление. Проверьте связь и попробуйте ещё раз.');
        setBusy(false);
      }
    }
  }
  return <dialog ref={dialog} className={s.removeDialog} aria-labelledby="delete-title" aria-describedby="delete-effect"
    onCancel={event => { event.preventDefault(); if (!busy) onCancel(); }}>
    <h2 id="delete-title">Удалить счёт «{receipt.title}»?</h2>
    <p id="delete-effect">Чек исчезнет у всех участников. Восстановить его будет невозможно.</p>
    {error && <p className={s.error} role="alert">{error}</p>}
    <div><button autoFocus className={s.cancelEdit} disabled={busy} onClick={onCancel}>Отмена</button>
      <button className={s.confirmRemoval} disabled={busy} onClick={confirm}>{busy ? 'Удаляем…' : 'Удалить у всех'}</button></div>
  </dialog>;
}


export function CreateReceiptPage({ profileName }: { profileName: string }) {
  const { beforeAction } = useNotificationPermission();
  const [title, setTitle] = useState('');
  const [ownerName, setOwnerName] = useState(() => profileName.trim().slice(0, 100));
  const [category, setCategory] = useState<ReceiptCategory | null>(null);
  const [payment, setPayment] = useState(false);
  const [phone, setPhone] = useState('');
  const [bank, setBank] = useState('');
  const [url, setUrl] = useState('');
  const [touched, setTouched] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const phoneInput = useRef<HTMLInputElement>(null);
  const sending = useRef(false);
  const [requestId] = useState(() => crypto.randomUUID());
  const normalized = normalizePaymentPhone(phone);
  const invalidPhone = payment && !normalized;
  const back = () => { if (!sending.current) window.location.hash = '/'; };

  async function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (sending.current) return;
    if (invalidPhone) {
      setTouched(true);
      phoneInput.current?.focus();
      return;
    }
    if (!title.trim() || !ownerName.trim()) {
      setError('Укажите название счёта и ваше имя.');
      return;
    }
    sending.current = true;
    setBusy(true);
    setError('');
    try {
      if (!await beforeAction()) return;
      const receipt = await requestJson<Receipt>('/receipts', 'POST', {
        requestId, title: title.trim(), ownerName, category,
        paymentPhone: payment ? normalized : null,
        paymentBank: payment ? bank.trim() || null : null,
        paymentUrl: payment ? url.trim() || null : null,
      });
      window.location.replace('#/receipts/' + encodeURIComponent(receipt.id));
    } catch (cause) {
      setError(cause instanceof ApiError ? cause.message : 'Нет связи с сервером. Повторите попытку.');
    } finally { sending.current = false; setBusy(false); }
  }
  return <form className={s.screen} onSubmit={create}>
    <main className={`${s.page} ${s.newReceiptPage}`}>
      <ScreenTitle title="Новый счёт" onBack={back} />
      <fieldset disabled={busy} className={`${s.paper} ${s.fields} ${s.newReceiptCard}`}>
        <label>Название счёта<input value={title} maxLength={100} required placeholder="Например, покупки на выходные"
          onChange={event => setTitle(event.target.value)} /></label>
        <label>Ваше имя<input value={ownerName} maxLength={100} required aria-describedby="owner-name-help"
          onChange={event => setOwnerName(event.target.value)} /></label>
        <small id="owner-name-help">Под этим именем вас увидят другие участники</small>
        <CategoryPicker value={category} onChange={setCategory}
          help={category === null ? 'Определим категорию при распознавании чека' : undefined} />
      </fieldset>
      <fieldset disabled={busy} className={`${s.paper} ${s.fields} ${s.newReceiptCard}`}>
        <label className={`${s.row} ${s.paymentToggle}`} data-expanded={payment}><Wallet aria-hidden="true" /><span className={s.grow}>Реквизиты для перевода</span>
          <input type="checkbox" checked={payment} onChange={event => setPayment(event.target.checked)} /></label>
        {payment && <>
          <label htmlFor="payment-phone">Мобильный телефон</label>
          <input ref={phoneInput} id="payment-phone" type="tel" inputMode="tel" autoComplete="tel"
            maxLength={32} placeholder="+7 (999) 123-45-67" value={phone}
            aria-invalid={touched && invalidPhone} aria-describedby={touched && invalidPhone ? 'phone-error' : undefined}
            onChange={event => setPhone(event.target.value)} onBlur={() => {
              setTouched(true);
              if (normalized) setPhone(formatPaymentPhone(normalized));
            }} />
          {touched && invalidPhone && <p id="phone-error" className={s.error}>Введите российский мобильный номер.</p>}
          <BankSelect value={bank} onChange={setBank} />
          <label>Ссылка для перевода · необязательно<input type="url" pattern="https://.+" maxLength={512}
            placeholder="https://…" value={url} onChange={event => setUrl(event.target.value)} /></label>
        </>}
      </fieldset>
      {error && <p className={s.errorBox} role="alert">{error}</p>}
    </main>
    <footer className={`${s.bottom} ${s.newReceiptFooter}`}><button className={s.primary} disabled={busy} type="submit">{busy ? 'Создаём…' : 'Создать счёт'}</button></footer>
  </form>;
}
