import { useEffect, useState, type FormEvent } from 'react';
import { ArrowLeft, Camera, Check, Pencil, Plus, Trash2 } from 'lucide-react';
import { money, quantityLabel, type Item, type PersonId } from './receipt';
import { useReceipt } from './useReceipt';
import { IssueInvite } from './Invitations';
import { requestJson, type AdminDelivery, type ReceiptDeliveryStatus } from './api';
import { AddItemForm } from './AddItemForm';
import { ReceiptPhotoImport } from './ReceiptPhotoImport';
import { ReceiptPhotos } from './ReceiptPhotos';
import { ReceiptMeta, ReceiptStamp } from './ReceiptPaper';
import { CategoryDialog, CategoryTag } from './ReceiptCategories';
import { Actions, IconButton, RefreshButton, ScreenTitle } from './ui';
import { NotificationPermissionNotice, useNotificationPermission } from './NotificationPermission';
import s from './App.module.css';

const deliveryLabels: Record<ReceiptDeliveryStatus['status'], string> = {
  pending: 'Не отправлено · в очереди',
  unavailable: 'Не отправлено · нет доступа к чату',
  sent: 'Отправлено',
  failed: 'Не отправлено · ошибка',
  unlinked: 'Канал уведомлений не выбран',
  unknown: 'Статус отправки неизвестен',
};

function DeliveryStatus({ delivery }: { delivery: ReceiptDeliveryStatus }) {
  return <small className={delivery.status === 'sent' ? s.done : undefined}>
    {delivery.isSummary && 'Сводка · '}{deliveryLabels[delivery.status]}
  </small>;
}

function useAdminDelivery(receiptId: string, enabled: boolean) {
  const [delivery, setDelivery] = useState<AdminDelivery | null>(null);
  const [deliveryError, setDeliveryError] = useState(false);
  useEffect(() => {
    if (!enabled) {
      setDelivery(null);
      setDeliveryError(false);
      return;
    }
    const controller = new AbortController();
    let timer: number | undefined;
    async function load() {
      try {
        const next = await requestJson<AdminDelivery>(`/receipts/${encodeURIComponent(receiptId)}/admin/delivery`,
          'GET', undefined, controller.signal);
        if (controller.signal.aborted) return;
        setDelivery(next);
        setDeliveryError(false);
        if (next.summary?.status === 'pending' || Object.values(next.participants).some(person => person.status === 'pending'))
          timer = window.setTimeout(load, 6000);
      } catch {
        if (controller.signal.aborted) return;
        setDelivery(null);
        setDeliveryError(true);
        timer = window.setTimeout(load, 6000);
      }
    }
    void load();
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [enabled, receiptId]);
  return { delivery, deliveryError };
}

export function ReceiptPage({ receiptId, adminMode }: { receiptId: string; adminMode: boolean }) {
  const { beforeAction } = useNotificationPermission();
  const { receipt, busy, error, live, perform } = useReceipt(receiptId);
  const [screen, setScreen] = useState<'receipt' | 'photo' | 'item'>('receipt');
  const [editingId, setEditingId] = useState<string | null>(null);
  const [editingCategory, setEditingCategory] = useState(false);
  const [tab, setTab] = useState<'people' | 'items' | 'photos'>('people');
  const [active, setActive] = useState<PersonId>('');
  const [self, setSelf] = useState('');
  const [addingLocal, setAddingLocal] = useState(false);
  const [localName, setLocalName] = useState('');
  const [attachment, setAttachment] = useState<{ target: string; participant: string } | null>(null);
  const [imported, setImported] = useState(0);
  const [tear, setTear] = useState(false);
  const adminEnabled = Boolean(receipt?.canSelectForOthers && adminMode);
  const showDelivery = adminEnabled && Boolean(receipt?.isCompleted) && tab === 'people' && screen === 'receipt';
  const { delivery, deliveryError } = useAdminDelivery(receiptId, showDelivery);
  const home = () => { window.location.hash = '/'; };
  const refresh = <RefreshButton label="Обновить чек" busy={busy} onClick={() => void perform()} />;

  if (!receipt) return <main className={s.page}>
    <ScreenTitle title="Чек" onBack={home} action={refresh} />
    <p role={error ? 'alert' : 'status'}>{error || (busy ? 'Загружаем чек…' : 'Чек ещё не загружен.')}</p>
  </main>;

  const { items, assignments, result, participants } = receipt;
  const owner = receipt.isOwner;
  const me = participants.find(person => person.id === receipt.myParticipantId);
  const editingLocked = receipt.isCompleted || Boolean(me?.finished);
  const admin = adminEnabled && !receipt.isCompleted;
  const localParticipants = owner ? participants.filter(person => person.isLocal) : [];
  const selectable = admin ? participants : participants.filter(person => person.id === me?.id || (owner && person.isLocal));
  const current = receipt.isCompleted ? me : selectable.find(person => person.id === active) ?? me ?? selectable[0];
  const managingLocal = owner && Boolean(current?.isLocal);
  const unclaimed = participants.filter(person => !person.joined && !person.finished && !person.isLocal);
  const mayAddLocal = admin && (participants.length === 0 || participants.some(person => !person.finished));
  const selectionLocked = receipt.isCompleted || Boolean(current?.finished);
  const confirmed = participants.filter(person => person.finished).length;
  const lastWithRemainder = current && !current.finished && confirmed === participants.length - 1 && result.unassigned > 0;
  const progress = result.total ? Math.round((result.total - result.unassigned) / result.total * 100) : 0;
  const selectedCount = current ? items.filter(item => assignments[item.id]?.includes(current.id)).length : 0;

  async function confirmSelection() {
    if (!current) return;
    const action = current.finished ? 'reopen' : 'finish';
    const target = encodeURIComponent(current.id);
    const prefix = managingLocal ? `/participants/local/${target}`
      : admin && current.id !== me?.id ? `/admin/participants/${target}` : '';
    const saved = await perform(prefix + '/' + action, 'POST');
    if (saved && action === 'finish' && !window.matchMedia('(prefers-reduced-motion: reduce)').matches)
      setTear(true);
  }

  async function addLocalParticipant(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !mayAddLocal || !localName.trim()) return;
    if (await perform('/participants/local', 'POST', { name: localName.trim() })) {
      setAddingLocal(false);
      setLocalName('');
    }
  }

  function edit(item?: Item) {
    setEditingId(item?.id ?? null);
    setScreen('item');
  }

  async function saveItem(name: string, amount: number, quantity: number, byPortion: boolean) {
    const success = await perform(editingId ? `/items/${editingId}` : '/items', editingId ? 'PUT' : 'POST',
      { name, amount, quantity, byPortion });
    if (success) setScreen('receipt');
    return success;
  }

  function toggle(itemId: string, personId: PersonId, count?: number) {
    const selected = count === undefined ? !assignments[itemId]?.includes(personId) : count > 0;
    void perform(`/items/${itemId}/participants/${personId}`, 'PUT', { selected, count, adminMode: admin });
  }

  if (screen === 'photo') return <ReceiptPhotoImport receipt={receipt} locked={!owner || editingLocked}
    busy={busy} error={error}
    onSave={(payload, photos) => perform('/items/import-with-photos', 'POST', payload, photos)}
    onReload={perform} onClose={count => { setImported(count ?? 0); setScreen('receipt'); }} />;

  if (screen === 'item') {
    const item = items.find(row => row.id === editingId);
    return <AddItemForm key={editingId ?? 'new'} initialItem={item} busy={busy}
      locked={editingLocked || !owner || Boolean(editingId && !item)} error={error}
      onAdd={saveItem} onCancel={() => setScreen('receipt')} />;
  }

  return <div className={s.screen}>
    <main className={s.page}>
      <nav className={s.between} aria-label="Навигация по чеку">
        <button type="button" className={s.link} onClick={home}><ArrowLeft /> Назад</button>
        <div className={s.row}>{refresh}{owner && !editingLocked && <Actions label="Действия счёта">{close =>
          <button type="button" disabled={busy} onClick={() => { close(); setEditingCategory(true); }}><Pencil /> Изменить категорию</button>}
        </Actions>}</div>
      </nav>
      {error && <p className={s.errorBox} role="alert">{error}</p>}
      <section className={`${s.paper} ${s.summary}`} aria-label="Общая сумма">
        <ReceiptMeta id={receipt.id} createdAt={receipt.createdAt} />
        <CategoryTag value={receipt.category} />
        <h1>{receipt.title}</h1>
        <small>Участников: {participants.length} · Позиций: {items.length}</small>
        <div className={s.paperTotal}>
          <div className={s.stack}><small className={s.paperLabel}>Итого по чеку</small>
            <strong className={s.bigMoney}>{money(result.total)}</strong></div>
          <ReceiptStamp key={receipt.instanceId} paid={receipt.isPaid} />
        </div>
        <progress className={s.progress} max={result.total || 1} value={result.total - result.unassigned} aria-label="Распределённая сумма" />
        <div className={s.between}><small role="status">{live ? 'В сети' : 'Автообновление'}</small>
          <small>Распределено <strong className={s.money}>{progress}%</strong></small></div>
        {receipt.phrase && <p className={s.receiptPhrase}>{receipt.phrase}</p>}
      </section>
      {editingCategory && owner && !editingLocked && <CategoryDialog
        value={receipt.categorySource === 1 ? receipt.category : null} automaticCategory={receipt.recognizedCategory}
        busy={busy} error={error} onSave={category => perform('/category', 'PUT', { category })}
        onClose={() => setEditingCategory(false)} />}
      <NotificationPermissionNotice />
      {owner && !me && !editingLocked && unclaimed.length > 0 && <div className={s.fields}>
        <label>Кто вы в этом счёте?
          <select value={self} onChange={event => setSelf(event.target.value)}>
            <option value="">Выберите своё имя</option>
            {unclaimed.map(person => <option key={person.id} value={person.id}>{person.name}</option>)}
          </select>
        </label>
        <button className={s.secondary} disabled={busy || !unclaimed.some(person => person.id === self)}
          onClick={async () => { if (await beforeAction()) await perform('/me/' + self, 'PUT'); }}>Это я</button>
      </div>}
      {!receipt.isCompleted && (admin ? selectable.length > 0 : localParticipants.length > 0) && <label>Выбор за участника
        <select value={current?.id ?? ''} onChange={event => setActive(event.target.value)}>
          {selectable.map(person => <option key={person.id} value={person.id}>
            {person.name}{person.id === me?.id ? ' · вы' : person.isLocal ? ' · локально' : ''}
          </option>)}
        </select>
      </label>}
      <div className={s.tabs} aria-label="Разделы чека">
        <button type="button" aria-pressed={tab === 'people'} onClick={() => setTab('people')}>Участники <span aria-hidden="true">{participants.length}</span></button>
        <button type="button" aria-pressed={tab === 'items'} onClick={() => setTab('items')}>Позиции <span aria-hidden="true">{items.length}</span></button>
        <button type="button" aria-pressed={tab === 'photos'} onClick={() => setTab('photos')}>Фото чеков</button>
      </div>
      <section className={s.stack} aria-label="Позиции" hidden={tab !== 'items'}>
        {owner && !editingLocked && <div className={s.entryActions}>
          <button type="button" className={s.secondary} disabled={busy} onClick={() => setScreen('photo')}><Camera /> Из фото</button>
          <button type="button" className={s.secondary} disabled={busy} onClick={() => edit()}><Plus /> Вручную</button>
        </div>}
        {imported > 0 && <p role="status">Добавлено позиций из фото: {imported}.</p>}
        {items.length ? <div className={`${s.paper} ${s.perforatedList}`}>
          <div className={s.paperMeta} aria-hidden="true"><span>Позиция</span><span>Сумма</span></div>
          {items.map(item => {
          const owners = assignments[item.id] ?? [];
          const selected = Boolean(current && owners.includes(current.id));
          const taken = Object.values(item.counts ?? {}).reduce((sum, count) => sum + count, 0);
          const mine = current ? item.counts?.[current.id] ?? 0 : 0;
          const portionUnit = Number.isInteger(item.purchaseQuantity ?? item.quantity) ? 'шт.' : 'порц.';
          return <article className={s.line} key={item.id}>
            <div className={s.itemRow}>
              {current && !item.byPortion && <IconButton label={`${selected ? 'Убрать' : 'Выбрать'}: ${item.name}`}
                aria-pressed={selected} disabled={busy || selectionLocked} onClick={() => toggle(item.id, current.id)}>
                <span className={s.selectCheck}>{selected && <Check />}</span>
              </IconButton>}
              <div className={`${s.stack} ${s.grow}`}><strong className={s.itemTitle}>{item.name}</strong>
                <small>{quantityLabel(item)} · {item.byPortion ? 'по порциям' : 'поровну'}</small></div>
              <strong className={s.money}>{money(item.amount)}</strong>
              {owner && !editingLocked && <Actions label={`Действия позиции «${item.name}»`}>{close => <>
                <button type="button" disabled={busy} onClick={() => { close(); edit(item); }}><Pencil /> Изменить</button>
                <button type="button" className={s.danger} disabled={busy} onClick={() => {
                  close(); void perform(`/items/${item.id}`, 'DELETE');
                }}><Trash2 /> Удалить</button>
              </>}</Actions>}
            </div>
            {!!owners.length && <div className={s.ownerList}>{participants.filter(person => owners.includes(person.id)).map(person =>
              <span key={person.id} className={s.tag}>{person.name}{item.byPortion && ` · ${item.counts?.[person.id]} ${portionUnit}`}</span>)}</div>}
            {current && item.byPortion && <div className={s.between}>
              <small>Свободно: {item.quantity - taken}</small>
              <div className={s.stepper}>
                <button disabled={busy || selectionLocked || mine === 0} aria-label={`Вернуть порцию: ${item.name}`}
                  onClick={() => toggle(item.id, current.id, mine - 1)}>−</button>
                <strong aria-live="polite">{mine} {portionUnit}</strong>
                <button disabled={busy || selectionLocked || taken >= item.quantity} aria-label={`Взять порцию: ${item.name}`}
                  onClick={() => toggle(item.id, current.id, mine + 1)}>+</button>
              </div>
            </div>}
          </article>;
        })}</div> : <p className={s.empty}>{owner ? 'Добавьте первую позицию' : 'Владелец пока не добавил позиции'}</p>}
      </section>
      {tab === 'photos' && <ReceiptPhotos receipt={receipt} />}
      {receipt.isCompleted && me && tab === 'people' && <section className={`${s.paper} ${s.fields}`}>
        <h2>{owner ? 'Итоги счёта' : 'Ваш итог'}</h2>
        {(owner ? participants : [me]).map(person => <div key={person.id} className={s.stack}>
          <strong>{person.name} — {money(result.totals[person.id] ?? 0)}</strong>
          {items.filter(item => assignments[item.id]?.includes(person.id)).map(item =>
            <small key={item.id}>{item.name}</small>)}
        </div>)}
        {receipt.payment?.bank && <p>Банк · {receipt.payment.bank}</p>}
        {receipt.payment?.phone && <p>Телефон · <code>{receipt.payment.phone}</code></p>}
        {receipt.payment?.url && <a className={s.primary} href={receipt.payment.url} target="_blank" rel="noreferrer">Перевести</a>}
      </section>}
      <section className={s.stack} aria-label="Участники" hidden={tab !== 'people'}>
        {showDelivery && <small role="status">{deliveryError ? 'Не удалось загрузить статусы отправки.' :
          delivery ? 'Статус уведомлений' : 'Проверяем отправку…'}</small>}
        {participants.length > 0 ? <div className={`${s.paper} ${s.perforatedList}`}>{participants.map(person => <div className={s.line} key={person.id}>
          <div className={s.row}>
          <span className={s.avatar}>{person.initial}</span>
          <div className={`${s.stack} ${s.grow}`}><strong>{person.name}{person.id === me?.id && ' · вы'}</strong>
            <small>{person.isLocal ? (person.finished ? 'Локально · подтверждено' : 'Локальный участник')
              : person.finished ? 'Подтверждено' : person.joined ? 'Выбирает позиции' : 'Место свободно'}</small>
            {showDelivery && delivery?.participants[person.id] && <DeliveryStatus delivery={delivery.participants[person.id]} />}</div>
          <strong className={s.money}>{money(result.totals[person.id] ?? 0)}</strong>
          </div>
          {owner && person.id !== me?.id && !receipt.isCompleted && <button className={s.link} type="button" disabled={busy}
            onClick={() => {
              if (window.confirm('Удалить «' + person.name + '» из счёта? Его позиции потребуется распределить заново.'))
                void perform('/participants/' + encodeURIComponent(person.id), 'DELETE');
            }}>Удалить участника</button>}
          {owner && person.isLocal && !receipt.isCompleted && <button className={s.link} type="button"
            aria-label={`Позиции участника «${person.name}»`} onClick={() => { setActive(person.id); setTab('items'); }}>
            {person.finished ? 'Посмотреть выбор' : 'Выбрать позиции'}</button>}
          {admin && person.isLocal && participants.some(candidate => candidate.joined && candidate.id !== me?.id &&
            !candidate.finished && !Object.values(assignments).some(ids => ids.includes(candidate.id))) &&
            (attachment?.target === person.id ? <form className={s.fields} onSubmit={async event => {
              event.preventDefault();
              if (!attachment.participant) return;
              if (await perform('/admin/participants/' + encodeURIComponent(person.id) + '/attach', 'POST',
                { joiningParticipantId: attachment.participant })) setAttachment(null);
            }}>
              <label>Участник<select required disabled={busy} value={attachment.participant}
                onChange={event => setAttachment({ target: person.id, participant: event.target.value })}>
                <option value="">Выберите участника</option>
                {participants.filter(candidate => candidate.joined && candidate.id !== me?.id && !candidate.finished &&
                  !Object.values(assignments).some(ids => ids.includes(candidate.id))).map(candidate =>
                  <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
              </select></label>
              <button className={s.primary} type="submit" disabled={busy || !attachment.participant}>Привязать</button>
              <button className={s.link} type="button" disabled={busy} onClick={() => setAttachment(null)}>Отмена</button>
            </form> : <button className={s.link} type="button" disabled={busy}
              onClick={() => setAttachment({ target: person.id, participant: '' })}>Привязать участника</button>)}
        </div>)}</div> : <p className={s.empty}>В чеке пока нет участников.</p>}
        {showDelivery && delivery?.summary && <DeliveryStatus delivery={delivery.summary} />}
        <div className={s.between}><small>Осталось разделить</small><strong>{money(result.unassigned)}</strong></div>
        {mayAddLocal && (addingLocal ? <form className={`${s.paper} ${s.fields}`} onSubmit={addLocalParticipant}>
          <label>Имя участника<input value={localName} maxLength={100} required disabled={busy}
            onChange={event => setLocalName(event.target.value)} /></label>
          <div className={s.row}><button type="submit" className={s.primary} disabled={busy || !localName.trim()}>Добавить</button>
            <button type="button" className={s.link} disabled={busy} onClick={() => { setAddingLocal(false); setLocalName(''); }}>Отмена</button></div>
        </form> : <button className={s.secondary} type="button" disabled={busy} onClick={() => setAddingLocal(true)}>
          <Plus /> Добавить локального участника</button>)}
        {owner && !receipt.isCompleted && <IssueInvite receiptId={receiptId} />}
        {admin && participants.length > 0 && <>
          <button className={s.secondary} disabled={busy || !items.length || result.unassigned > 0}
            onClick={() => void perform('/admin/finish-all', 'POST')}>Завершить за всех</button>
          <small>Бот пришлёт сводку по всем участникам только вам.</small>
          {owner && !editingLocked && <button className={s.link} disabled={busy} onClick={() => void perform('/reset', 'POST')}>Сбросить общий выбор</button>}
        </>}
      </section>
    </main>
    {(current || receipt.isCompleted) && <footer className={`${s.bottom} ${s.personalFooter}`}>
      <div className={tear ? `${s.personalContent} ${s.tear}` : s.personalContent}
        onAnimationEnd={() => setTear(false)}>
      {current && <div className={s.between}>
        <div className={s.stack}><small className={s.paperLabel}>{admin || managingLocal ? current.name : 'Ваша доля'}</small>
          <strong className={s.bigMoney}>{money(result.totals[current.id] ?? 0)}</strong></div>
        <div className={s.personalSelection}><small>Выбрано позиций: {selectedCount}</small>
          {current.finished && <small className={s.done}>Подтверждено</small>}</div>
      </div>}
      {receipt.isCompleted ? <small role="status" className={s.completionNote}>Распределение завершено. Банковские переводы не проверяются.</small> : current &&
        <button className={s.primary} disabled={busy || (!current.finished && !items.length) || Boolean(lastWithRemainder)}
          onClick={confirmSelection}>{current.finished ? 'Изменить выбор' : 'Подтвердить выбор'}</button>}
      {lastWithRemainder && <small>Распределите остаток, чтобы подтвердить выбор.</small>}
      </div>
    </footer>}
  </div>;
}
