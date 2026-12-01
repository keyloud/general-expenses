import { useEffect, useRef, useState, type ChangeEvent, type FormEvent } from 'react';
import { ApiError, recognizeReceiptPhoto } from './api';
import { money } from './receipt';
import { assembleImport, draftWithOverallAdjustment, reconcilesDifference, toImportItem,
  type DraftItem, type ImportItem, type RecognizedPhoto } from './receiptImport';
import s from './ReceiptPhotoImport.module.css';

const maxPhotos = 5;
const maxBytes = 4 * 1024 * 1024;
const splitError = 'Для режима «По порциям» нужно от 1 до 999 порций с одинаковой ценой в целых копейках. Проверьте сумму и количество или выберите «Поровну».';
type Photo = { id: string; file: File; url: string; result?: RecognizedPhoto; error?: string };
type Props = {
  receiptId: string;
  title: string;
  locked: boolean;
  busy: boolean;
  error: string;
  onSave: (importId: string, items: ImportItem[]) => Promise<boolean>;
  onReload: () => Promise<boolean>;
  onClose: (savedCount?: number) => void;
};

function Preview({ photo, alt }: { photo: Photo; alt: string }) {
  const [unavailable, setUnavailable] = useState(false);
  return unavailable ? <span className={s.noPreview}>Просмотр фото недоступен на этом устройстве</span>
    : <img src={photo.url} alt={alt} onError={() => setUnavailable(true)} />;
}

export function ReceiptPhotoImport({ receiptId, title, locked, busy, error, onSave, onReload, onClose }: Props) {
  const dialog = useRef<HTMLDialogElement>(null);
  const camera = useRef<HTMLInputElement>(null);
  const files = useRef<HTMLInputElement>(null);
  const source = useRef<HTMLDetailsElement>(null);
  const fileTarget = useRef<string | null>(null);
  const urls = useRef(new Set<string>());
  const abort = useRef<AbortController | null>(null);
  const [importId] = useState(() => crypto.randomUUID());
  const [photos, setPhotos] = useState<Photo[]>([]);
  const [original, setOriginal] = useState<string | null>(null);
  const [step, setStep] = useState<'photos' | 'review'>('photos');
  const [working, setWorking] = useState('');
  const [problem, setProblem] = useState('');
  const [draft, setDraft] = useState<DraftItem[]>([]);
  const [recognition, setRecognition] = useState<ReturnType<typeof assembleImport> | null>(null);
  const [edit, setEdit] = useState<DraftItem | null>(null);
  const [editError, setEditError] = useState('');
  const [changed, setChanged] = useState(false);
  const [acceptDifference, setAcceptDifference] = useState(false);
  const [saveFailed, setSaveFailed] = useState(false);

  useEffect(() => {
    const modal = dialog.current!;
    const currentUrls = urls.current;
    modal.showModal();
    return () => {
      abort.current?.abort();
      // Оригиналы доступны в браузере только пока открыт импорт.
      for (const url of currentUrls) URL.revokeObjectURL(url);
      currentUrls.clear();
      modal.close();
    };
  }, []);

  function release(photo: Photo) {
    URL.revokeObjectURL(photo.url);
    urls.current.delete(photo.url);
  }

  function pick(input: HTMLInputElement | null, replace?: string) {
    fileTarget.current = replace ?? null;
    input?.click();
  }

  function selected(event: ChangeEvent<HTMLInputElement>) {
    const chosen = Array.from(event.target.files ?? []);
    event.target.value = '';
    const replace = fileTarget.current;
    if (!chosen.length) return;
    const added = replace ? chosen.slice(0, 1) : chosen;
    if (!replace && photos.length + added.length > maxPhotos) {
      setProblem('Можно добавить до пяти снимков. Выберите меньше файлов.');
      return;
    }
    if (added.some(photo => photo.size < 12 || photo.size > maxBytes)) {
      setProblem('Выберите фото размером до 4 МБ каждое.');
      return;
    }
    const next = added.map(file => {
      const url = URL.createObjectURL(file);
      urls.current.add(url);
      return { id: crypto.randomUUID(), file, url };
    });
    if (replace) {
      const old = photos.find(photo => photo.id === replace);
      if (old) release(old);
      setPhotos(photos.map(photo => photo.id === replace ? next[0] : photo));
    } else setPhotos([...photos, ...next]);
    setOriginal(next[0].id);
    setProblem('');
  }

  function move(index: number, offset: number) {
    const next = photos.slice();
    const other = index + offset;
    [next[index], next[other]] = [next[other], next[index]];
    setPhotos(next);
  }

  function removePhoto(photo: Photo) {
    release(photo);
    setPhotos(photos.filter(item => item.id !== photo.id));
    if (original === photo.id) setOriginal(null);
    setProblem('');
  }

  async function recognize() {
    if (abort.current) return;
    const controller = new AbortController();
    abort.current = controller;
    const next = photos.slice();
    setProblem('');
    try {
      for (const [index, photo] of photos.entries()) {
        if (photo.result) continue;
        setWorking(`Распознаём фото ${index + 1} из ${photos.length}…`);
        try {
          const result = await recognizeReceiptPhoto(receiptId, photo.file, controller.signal);
          if (!result.items.length && !result.hasReceiptEvidence)
            throw new ApiError('Строки не читаются. Переснимите эту часть или уберите её.', 422);
          next[index] = { ...photo, result, error: undefined };
        } catch (cause) {
          if (controller.signal.aborted) return;
          const message = cause instanceof ApiError ? cause.message : 'Нет ответа от сервера. Повторите распознавание.';
          next[index] = { ...photo, error: message };
          if (cause instanceof ApiError && [401, 403, 404, 409, 429, 503].includes(cause.status)) break;
        }
      }
      if (controller.signal.aborted) return;
      setPhotos(next);
      const completed = next.flatMap(({ id, result }) => result ? [{ id, result }] : []);
      if (completed.length < next.length) {
        setProblem('Проверьте помеченные снимки. Успешно распознанные части уже готовы.');
        return;
      }
      const assembled = assembleImport(completed);
      if (!assembled.rows.length || !assembled.hasReceiptEvidence) {
        setProblem('Не удалось распознать чек. Добавьте снимок с итогом или переснимите чек целиком.');
        return;
      }
      setDraft(assembled.rows);
      setRecognition(assembled);
      setOriginal(null);
      setAcceptDifference(false);
      setChanged(false);
      setSaveFailed(false);
      setStep('review');
    } finally {
      abort.current = null;
      if (!controller.signal.aborted) setWorking('');
    }
  }

  function openEditor(row?: DraftItem) {
    setEdit(row ?? { id: crypto.randomUUID(), name: '', quantity: '', unit: '', price: '', amount: '', byPortion: true });
    setEditError('');
  }

  function applyEdit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!edit) return;
    const item = toImportItem(edit);
    if (!item) {
      setEditError('Укажите название и сумму позиции до 1 000 000 ₽. Количество и цену за единицу можно заполнить по фото.');
      return;
    }
    if (edit.byPortion && !item.byPortion) {
      setEditError(splitError);
      return;
    }
    const row = { ...edit, warning: undefined, discount: undefined };
    setDraft(draft.some(item => item.id === edit.id) ? draft.map(item => item.id === edit.id ? row : item) : [...draft, row]);
    setEdit(null);
    setChanged(true);
    setAcceptDifference(false);
  }

  function removeRow(id: string) {
    setDraft(draft.filter(row => row.id !== id));
    setEdit(null);
    setChanged(true);
    setAcceptDifference(false);
  }

  const items = draft.map(toImportItem);
  // Суммы остаются в сверке, даже когда для строки ещё нужно выбрать режим деления.
  const splitConflicts = draft.map((row, index) => row.byPortion && items[index]?.byPortion === false);
  const total = recognition?.total ?? null;
  const adjustments = recognition?.adjustments ?? [];
  const warnings = recognition?.warnings ?? [];
  const validItems = items.filter(item => item !== null);
  const draftSum = validItems.reduce((sum, item) => sum + item.amount, 0);
  const sumKnown = validItems.length === draft.length;
  const difference = total === null || !sumKnown ? null : draftSum - total;
  const explainedDifference = reconcilesDifference(difference, adjustments);
  const canApplyAdjustment = explainedDifference && draftSum > 0 && !recognition?.conflictingTotals &&
    adjustments.every(adjustment => adjustment.includedInItems || !adjustment.forItem);
  const needsAcknowledgement = Boolean(recognition?.conflictingTotals) || warnings.length > 0 ||
    (difference !== null && difference !== 0) || draft.some(row => row.warning);
  const valid = sumKnown && !splitConflicts.includes(true) && draft.length > 0 && draft.length <= 250;
  const selectedPhoto = photos.find(photo => photo.id === original);

  async function save() {
    if (!valid || (needsAcknowledgement && !acceptDifference)) return;
    setSaveFailed(false);
    if (await onSave(importId, validItems)) onClose(validItems.length);
    else setSaveFailed(true);
  }

  function backToPhotos() {
    if (changed && !window.confirm('При повторной сборке списка исправления черновика будут сброшены. Вернуться к снимкам?')) return;
    setStep('photos');
    setEdit(null);
    setOriginal(photos[0]?.id ?? null);
  }

  return <dialog ref={dialog} className={s.dialog} aria-labelledby="photo-import-title"
    onCancel={e => { e.preventDefault(); if (!busy) onClose(); }}>
    <header className={s.header}>
      <div><p>{title}</p><h2 id="photo-import-title">{step === 'photos' ? 'Добавить из фото' : 'Проверьте позиции'}</h2></div>
      <button disabled={busy} className={s.close} type="button" onClick={() => onClose()} aria-label="Закрыть импорт">×</button>
    </header>
    <div className={s.body}>
      {locked && <p className={s.notice} role="alert">Чек сейчас закрыт для редактирования.</p>}
      {step === 'photos' ? <>
        <input ref={camera} type="file" accept="image/*" capture="environment" onChange={selected} hidden />
        <input ref={files} type="file" accept="image/*,.heic,.heif" multiple onChange={selected} hidden />
        {photos.length === 0
          ? <p className={s.empty}>Снимите чек целиком или разделите длинный чек на несколько фото.</p>
          : <ol className={s.photos} aria-label="Снимки по порядку">{photos.map((photo, index) =>
            <li key={photo.id} className={s.photo}>
              <button className={s.tinyPreview} type="button" aria-label={`Увеличить фото ${index + 1}`}
                aria-pressed={photo.id === original} onClick={() => setOriginal(photo.id)}><Preview photo={photo} alt="" /></button>
              <div className={s.photoInfo}>
                <strong>Фото {index + 1}</strong>
                {photo.result && <span>Распознано ✓</span>}
                {photo.error && <span className={s.photoError}>{photo.error}</span>}
                <div className={s.photoActions}>
                  <button type="button" disabled={!!working} onClick={() => pick(files.current, photo.id)}>Заменить</button>
                  <button type="button" disabled={!!working} onClick={() => removePhoto(photo)}>Убрать</button>
                  <button type="button" disabled={!!working || index === 0} onClick={() => move(index, -1)}
                    aria-label={`Переместить фото ${index + 1} выше`}>↑</button>
                  <button type="button" disabled={!!working || index === photos.length - 1} onClick={() => move(index, 1)}
                    aria-label={`Переместить фото ${index + 1} ниже`}>↓</button>
                </div>
              </div>
            </li>)}</ol>}
        {selectedPhoto && <div className={s.preview}><Preview key={selectedPhoto.id} photo={selectedPhoto} alt="Выбранная часть бумажного чека" /></div>}
        <div className={s.picker}>
          <button type="button" disabled={locked || !!working || photos.length >= maxPhotos} onClick={() => pick(camera.current)}>Сфотографировать</button>
          <button type="button" disabled={locked || !!working || photos.length >= maxPhotos} onClick={() => pick(files.current)}>Выбрать фото</button>
        </div>
        <p className={s.hint}>{photos.length} из {maxPhotos} · до 4 МБ каждое. Для длинного чека захватите 2–3 строки с предыдущего кадра.</p>
        {problem && <p className={s.notice} role="alert">{problem}</p>}
      </> : <>
        <details ref={source} className={s.original}>
          <summary>Оригинал чека <small>{photos.length} фото</small></summary>
          <div className={s.photoTabs} aria-label="Оригинальные снимки">{photos.map((photo, index) =>
            <button type="button" key={photo.id} aria-pressed={(selectedPhoto ?? photos[0]).id === photo.id}
              onClick={() => setOriginal(photo.id)}>Фото {index + 1}</button>)}</div>
          <div className={s.preview}><Preview key={(selectedPhoto ?? photos[0]).id}
            photo={selectedPhoto ?? photos[0]} alt="Оригинал бумажного чека" /></div>
        </details>
        <ul className={s.draft} aria-label="Позиции черновика">{draft.map((row, index) =>
          <li key={row.id}>
            <button className={s.row} type="button" disabled={busy} onClick={() => openEditor(row)}>
              <span><strong>{row.name}</strong><small>{row.quantity || 'Количество не прочитано'}{row.unit && ' ' + row.unit}
                {row.price && ' · ' + row.price + ' ₽ за ед.'}
                {!!row.discount && ' · скидка ' + money(row.discount)} · {row.byPortion ? 'по порциям' : 'поровну'}</small></span>
              <strong>{items[index] ? money(items[index].amount) : 'Уточнить'}</strong>
            </button>
            {row.warning && <p className={s.rowWarning}>{row.warning}</p>}
            {splitConflicts[index] && <p className={s.rowWarning}>{splitError}</p>}
            {row.photoId && <button type="button" className={s.link} onClick={() => {
              setOriginal(row.photoId!);
              source.current!.open = true;
              source.current!.scrollIntoView({ block: 'nearest' });
            }}>Фото {photos.findIndex(p => p.id === row.photoId) + 1}</button>}
          </li>)}</ul>
        {edit ? <form className={s.editor} onSubmit={applyEdit}>
          <h3>Проверить позицию</h3>
          <label>Название<input autoFocus required maxLength={100} value={edit.name} onChange={e => setEdit({ ...edit, name: e.target.value })} /></label>
          <div className={s.editorFields}>
            <label>Количество<input inputMode="decimal" value={edit.quantity}
              onChange={e => setEdit({ ...edit, quantity: e.target.value })} /></label>
            <label>Единица измерения<input maxLength={16} value={edit.unit}
              onChange={e => setEdit({ ...edit, unit: e.target.value })} /></label>
            <label>Цена за единицу, ₽<input inputMode="decimal" value={edit.price}
              onChange={e => setEdit({ ...edit, price: e.target.value })} /></label>
            <label>Сумма позиции, ₽<input inputMode="decimal" value={edit.amount}
              onChange={e => setEdit({ ...edit, amount: e.target.value })} /></label>
          </div>
          <label>Как делить<select value={edit.byPortion ? 'portions' : 'equal'}
            onChange={e => { setEdit({ ...edit, byPortion: e.target.value === 'portions' }); setEditError(''); }}>
            <option value="portions">По порциям</option><option value="equal">Поровну</option>
          </select></label>
          {editError && <p className={s.notice} role="alert">{editError}</p>}
          <div className={s.picker}>
            <button type="submit">Готово</button>
            {draft.some(row => row.id === edit.id) && <button type="button" onClick={() => removeRow(edit.id)}>Убрать позицию</button>}
            <button type="button" onClick={() => setEdit(null)}>Отмена</button>
          </div>
        </form> : <button type="button" className={s.link} disabled={busy || draft.length >= 250} onClick={() => openEditor()}>+ Добавить пропущенную позицию</button>}
        <button type="button" className={s.link} disabled={busy} onClick={backToPhotos}>Изменить снимки</button>
        {adjustments.length > 0 && <details className={s.original}>
          <summary>Скидки, наценки и округление</summary>
          {adjustments.map((adjustment, index) => <p key={index} className={s.sum}>
            <span>{adjustment.label}{adjustment.includedInItems && ' · уже учтено в позициях'}</span>
            <span>{adjustment.amount === null ? 'Сверьте с фото' : money(adjustment.amount)}</span>
          </p>)}
        </details>}
      </>}
    </div>
    <footer className={s.footer}>
      {step === 'photos' ? <>
        <button className={s.primary} type="button" disabled={locked || !photos.length || !!working} onClick={() => void recognize()}>
          {working || 'Распознать снимки'}
        </button>
        <span className={s.srOnly} role="status">{working}</span>
      </> : <>
        <div className={s.sum}><span>Сумма позиций</span><strong>{sumKnown ? money(draftSum) : 'Уточните цены'}</strong></div>
        {recognition?.subtotal != null && <div className={s.sum}><span>Подытог на фото</span><span>{money(recognition.subtotal)}</span></div>}
        <div className={s.sum}><span>Итого на фото</span><span>{recognition?.printedTotal == null ? 'Не найдено' : money(recognition.printedTotal)}</span></div>
        {recognition?.qrTotal != null && <div className={s.sum}><span>Итого в фискальном QR</span><span>{money(recognition.qrTotal)}</span></div>}
        {difference !== null && <p className={difference ? s.notice : s.matched} role="status">
          {difference ? 'Разница с итогом — ' + money(Math.abs(difference)) + '.' : 'Суммы совпадают ✓'}
        </p>}
        {recognition?.conflictingTotals && <p className={s.notice}>Найдены разные итоги. Сверьте снимки и фискальный QR.</p>}
        {warnings.map(warning => <p key={warning} className={s.notice}>{warning}</p>)}
        {explainedDifference && <p className={s.notice}>Разница объясняется скидками, наценками или округлением из чека.</p>}
        {canApplyAdjustment && <button className={s.link} type="button" disabled={Boolean(edit) || busy || locked}
          onClick={() => {
            setDraft(draftWithOverallAdjustment(draft, validItems, total!));
            setChanged(true);
            setAcceptDifference(false);
          }}>Распределить разницу по позициям</button>}
        {needsAcknowledgement && <label className={s.ack}><input type="checkbox" checked={acceptDifference}
          onChange={e => setAcceptDifference(e.target.checked)} /> Я сверил позиции с фото</label>}
        {draft.length > 250 && <p className={s.notice} role="alert">За один раз можно добавить до 250 позиций. Уберите лишние строки.</p>}
        {saveFailed && <p className={s.notice} role="alert">{error || 'Не удалось добавить позиции. Черновик сохранён на этом экране.'}</p>}
        {saveFailed && <button className={s.link} type="button" disabled={busy} onClick={() => void onReload()}>Обновить чек</button>}
        <button className={s.primary} type="button" disabled={locked || busy || Boolean(edit) || !valid || (needsAcknowledgement && !acceptDifference)}
          onClick={() => void save()}>{busy ? 'Сохраняем…' : `Добавить позиции · ${draft.length}`}</button>
      </>}
    </footer>
  </dialog>;
}
