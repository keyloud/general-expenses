import { useEffect, useRef, useState, type ChangeEvent, type FormEvent } from 'react';
import { Camera, ImageOff, Pencil, Plus, Trash2 } from 'lucide-react';
import { ApiError, maxReceiptPhotos as maxPhotos, maxReceiptPhotoBytes as maxBytes, recognizeReceiptPhoto, type Receipt } from './api';
import { money } from './receipt';
import { assembleImport, draftWithOverallAdjustment, reconcilesDifference, toImportItem,
  type DraftItem, type ImportItem, type ImportPayload, type RecognizedPhoto } from './receiptImport';
import s from './ReceiptPhotoImport.module.css';
import app from './App.module.css';
import { IconButton, RefreshButton, ScreenTitle } from './ui';
import { SortablePhotos } from './SortablePhotos';
import { CategoryPicker, categoryName, type CategorySelection } from './ReceiptCategories';

const splitError = 'Для режима «По порциям» нужно от 1 до 999 порций с одинаковой ценой в целых копейках. Проверьте сумму и количество или выберите «Поровну».';
type Photo = { id: string; file: File; url: string; result?: RecognizedPhoto; error?: string };
type Props = {
  receipt: Receipt;
  locked: boolean;
  busy: boolean;
  error: string;
  onSave: (payload: ImportPayload, photos: File[]) => Promise<boolean>;
  onReload: () => Promise<boolean>;
  onClose: (savedCount?: number) => void;
};

function Preview({ photo, alt, compact = false }: { photo: Photo; alt: string; compact?: boolean }) {
  const [unavailable, setUnavailable] = useState(false);
  return unavailable ? (compact ? <ImageOff /> : <span className={s.noPreview}>Просмотр фото недоступен на этом устройстве</span>)
    : <img src={photo.url} alt={alt} onError={() => setUnavailable(true)} />;
}

export function ReceiptPhotoImport({ receipt, locked, busy, error, onSave, onReload, onClose }: Props) {
  const { id: receiptId, title } = receipt;
  const files = useRef<HTMLInputElement>(null);
  const source = useRef<HTMLDetailsElement>(null);
  const content = useRef<HTMLElement>(null);
  const editor = useRef<HTMLFormElement>(null);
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
  const [categorySelection, setCategorySelection] = useState<CategorySelection>();
  const [edit, setEdit] = useState<DraftItem | null>(null);
  const [editError, setEditError] = useState('');
  const [changed, setChanged] = useState(false);
  const [acceptDifference, setAcceptDifference] = useState(false);
  const [saveFailed, setSaveFailed] = useState(false);

  useEffect(() => {
    const currentUrls = urls.current;
    return () => {
      abort.current?.abort();
      // Оригиналы доступны в браузере только пока открыт импорт.
      for (const url of currentUrls) URL.revokeObjectURL(url);
      currentUrls.clear();
    };
  }, []);

  function release(photo: Photo) {
    URL.revokeObjectURL(photo.url);
    urls.current.delete(photo.url);
  }

  function selected(event: ChangeEvent<HTMLInputElement>) {
    const chosen = Array.from(event.target.files ?? []);
    event.target.value = '';
    if (!chosen.length || locked || working) return;
    if (photos.length + chosen.length > maxPhotos) {
      setProblem('Можно добавить до пяти снимков. Выберите меньше файлов.');
      return;
    }
    if (chosen.some(photo => photo.size < 12 || photo.size > maxBytes)) {
      setProblem('Выберите фото размером до 4 МБ каждое.');
      return;
    }
    const next = chosen.map(file => {
      const url = URL.createObjectURL(file);
      urls.current.add(url);
      return { id: crypto.randomUUID(), file, url };
    });
    setPhotos([...photos, ...next]);
    setProblem('');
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
      setCategorySelection(undefined);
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

  useEffect(() => {
    content.current?.scrollTo(0, 0);
  }, [step]);

  useEffect(() => {
    if (edit) editor.current?.querySelector('input')?.focus();
  }, [edit?.id]);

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
  const suggestedCategory = recognition?.suggestedCategory ?? null;
  const manualCategory = receipt.categorySource === 1 ? receipt.category : null;
  const selectedCategory = categorySelection === undefined ? manualCategory : categorySelection.category;
  const automaticCategory = (receipt.categorySource === 0 ? receipt.category : receipt.recognizedCategory) ?? suggestedCategory;
  const categoryHelp = recognition?.categoryConflict ? 'На снимках распознаны разные категории. Можно выбрать вручную.'
    : receipt.category != null && suggestedCategory != null && suggestedCategory !== 0 && receipt.category !== suggestedCategory
      ? `Распознано «${categoryName(suggestedCategory)}». Текущая категория — «${categoryName(receipt.category)}».`
      : selectedCategory != null ? 'Категория выбрана вручную.'
        : automaticCategory != null ? 'Определено автоматически' : undefined;

  async function save() {
    if (!valid || (needsAcknowledgement && !acceptDifference)) return;
    setSaveFailed(false);
    const payload = { importId, items: validItems, recognizedCategory: suggestedCategory, categorySelection };
    if (await onSave(payload, photos.map(photo => photo.file))) onClose(validItems.length);
    else setSaveFailed(true);
  }

  function backToPhotos() {
    if (changed && !window.confirm('При повторной сборке списка исправления черновика будут сброшены. Вернуться к снимкам?')) return;
    setStep('photos');
    setEdit(null);
    setOriginal(null);
  }

  const rowWarnings = draft.flatMap(row => row.warning ? [row.warning] : []);
  const commonRowWarnings = [...new Set(rowWarnings.filter((warning, index) => rowWarnings.indexOf(warning) !== index))]
    .filter(warning => !warnings.includes(warning));
  return <div className={app.screen}>
    <main ref={content} className={app.page}>
      <ScreenTitle title={step === 'photos' ? 'Добавить из фото' : 'Проверить позиции'} detail={title}
        onBack={busy ? undefined : step === 'photos' ? () => onClose() : backToPhotos} />
      {locked && <p className={app.errorBox} role="alert">Чек сейчас закрыт для редактирования.</p>}
      {step === 'photos' ? <>
        <input ref={files} type="file" accept="image/*,.heic,.heif" multiple onChange={selected} hidden />
        <div className={app.between}><h2>Фотографии чека</h2><small>{photos.length} из {maxPhotos}</small></div>
        {photos.length === 0 ? <p className={app.empty}>Добавьте первый снимок чека</p> :
          <SortablePhotos photos={photos} locked={locked || Boolean(working)} onChange={setPhotos} onRemove={removePhoto}
            renderPhoto={(photo, index, overlay) => <>
              {overlay ? <span className={s.tinyPreview}><Preview photo={photo} alt="" compact /></span> :
                <button className={s.tinyPreview} type="button" aria-label={`Увеличить фото ${index + 1}`}
                  aria-pressed={photo.id === original} onClick={() => setOriginal(photo.id === original ? null : photo.id)}>
                  <Preview photo={photo} alt="" compact />
                </button>}
              <div className={s.photoInfo}><strong>Фото {index + 1}</strong>
                <small className={s.filename} title={photo.file.name}>{photo.file.name}</small>
                {photo.result && <small>Распознано</small>}
                {photo.error && <small className={app.error}>{photo.error}</small>}
              </div>
            </>} />}
        {selectedPhoto && <div className={s.preview}><Preview key={selectedPhoto.id} photo={selectedPhoto} alt="Часть бумажного чека" /></div>}
        <button className={s.addPhoto} type="button" disabled={locked || !!working || photos.length >= maxPhotos}
          onClick={() => files.current?.click()}><Camera /> Добавить фото</button>
        {photos.length > 1 && <small>Перетащите фото за ручку справа, чтобы изменить порядок.</small>}
        <small>До 4 МБ на фото. Для длинного чека оставляйте 2–3 общие строки на соседних снимках.</small>
        {problem && <p className={app.errorBox} role="alert">{problem}</p>}
      </> : <>
        <section className={`${app.paper} ${app.stack}`} aria-label="Категория чека">
          <CategoryPicker value={selectedCategory} automaticCategory={automaticCategory} help={categoryHelp}
            disabled={busy || locked} onChange={category => { setCategorySelection({ category }); setChanged(true); }} />
        </section>
        <section className={`${app.paper} ${app.stack}`} aria-label="Сверка сумм">
          <div className={app.between}><small className={app.paperLabel}>Сумма позиций</small>
            <strong className={app.money}>{sumKnown ? money(draftSum) : 'Уточните цены'}</strong></div>
          {recognition?.subtotal != null && <div className={app.between}><small>Подытог на фото</small><span className={app.money}>{money(recognition.subtotal)}</span></div>}
          <div className={app.between}><small>Итого на фото</small><span className={app.money}>{recognition?.printedTotal == null ? 'Не найдено' : money(recognition.printedTotal)}</span></div>
          {recognition?.qrTotal != null && <div className={app.between}><small>Итого в фискальном QR</small><span className={app.money}>{money(recognition.qrTotal)}</span></div>}
          {difference !== null && <p className={difference ? app.error : app.done} role="status">
            {difference ? 'Расхождение: ' + money(Math.abs(difference)) : 'Суммы совпадают'}
          </p>}
          {recognition?.conflictingTotals && <p className={app.error}>Найдены разные итоги. Сверьте снимки и фискальный QR.</p>}
          {warnings.map(warning => <p key={warning} className={app.error}>{warning}</p>)}
          {commonRowWarnings.map(warning => <p className={app.error} key={warning}>{warning}</p>)}
          {splitConflicts.includes(true) && <p className={app.error}>{splitError}</p>}
          {explainedDifference && <p className={app.error}>Разница объясняется скидками, наценками или округлением из чека.</p>}
          {canApplyAdjustment && <button className={app.link} type="button" disabled={Boolean(edit) || busy || locked}
            onClick={() => {
              setDraft(draftWithOverallAdjustment(draft, validItems, total!));
              setChanged(true);
              setAcceptDifference(false);
            }}>Распределить разницу по позициям</button>}
          {needsAcknowledgement && <label className={s.ack}><input type="checkbox" checked={acceptDifference}
            onChange={e => setAcceptDifference(e.target.checked)} /> Я сверил позиции с фото</label>}
        </section>
        <details ref={source} className={s.original}>
          <summary>Оригинал чека <small>{photos.length} фото</small></summary>
          <div className={s.photoTabs} aria-label="Оригинальные снимки">{photos.map((photo, index) =>
            <button type="button" key={photo.id} className={app.secondary} aria-pressed={(selectedPhoto ?? photos[0]).id === photo.id}
              onClick={() => setOriginal(photo.id)}>Фото {index + 1}</button>)}</div>
          <div className={s.preview}><Preview key={(selectedPhoto ?? photos[0]).id}
            photo={selectedPhoto ?? photos[0]} alt="Оригинал бумажного чека" /></div>
        </details>
        {edit && <form ref={editor} className={`${app.card} ${app.fields}`} onSubmit={applyEdit}>
          <h2>Проверить позицию</h2>
          <label>Название<input required maxLength={100} value={edit.name} onChange={e => setEdit({ ...edit, name: e.target.value })} /></label>
          <div className={app.fieldRow}>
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
          {editError && <p className={app.errorBox} role="alert">{editError}</p>}
          <div className={app.entryActions}>
            <button className={app.primary} type="submit" disabled={locked}>Готово</button>
            <button className={app.secondary} type="button" onClick={() => setEdit(null)}>Отмена</button>
          </div>
        </form>}
        <div className={app.between}><h2>Распознанные позиции</h2><small>{draft.length}</small></div>
        <ul className={`${app.paper} ${app.perforatedList} ${s.draft}`} aria-label="Позиции черновика">{draft.map((row, index) =>
          <li key={row.id} className={app.line}>
            <div className={app.row}>
              <div className={`${app.stack} ${app.grow}`}><strong className={app.itemTitle}>{row.name}</strong>
                <small>{row.quantity || 'Количество не прочитано'}{row.unit && ' ' + row.unit}
                  {row.price && ' · ' + row.price + ' ₽ за ед.'}
                  {!!row.discount && ' · скидка ' + money(row.discount)} · {row.byPortion ? 'по порциям' : 'поровну'}</small>
                <strong className={app.money}>{items[index] ? money(items[index].amount) : 'Уточнить'}</strong>
              </div>
              <IconButton label={`Изменить: ${row.name}`} disabled={busy || locked} onClick={() => openEditor(row)}><Pencil /></IconButton>
              <IconButton label={`Удалить: ${row.name}`} disabled={busy || locked} onClick={() => removeRow(row.id)}><Trash2 /></IconButton>
            </div>
            {row.warning && <p className={app.error}>{commonRowWarnings.includes(row.warning) || warnings.includes(row.warning)
              ? 'Сверьте с оригиналом' : row.warning}</p>}
            {splitConflicts[index] && <p className={app.error}>Проверьте режим распределения</p>}
            {row.photoId && <button type="button" className={app.link} onClick={() => {
              setOriginal(row.photoId!);
              source.current!.open = true;
              source.current!.scrollIntoView({ block: 'nearest' });
            }}>Фото {photos.findIndex(p => p.id === row.photoId) + 1}</button>}
          </li>)}</ul>
        {!edit && <button type="button" className={app.link} disabled={busy || locked || draft.length >= 250}
          onClick={() => openEditor()}><Plus /> Добавить позицию</button>}
        {adjustments.length > 0 && <details className={s.original}>
          <summary>Скидки, наценки и округление</summary>
          {adjustments.map((adjustment, index) => <p key={index} className={app.between}>
            <span>{adjustment.label}{adjustment.includedInItems && ' · уже учтено в позициях'}</span>
            <span>{adjustment.amount === null ? 'Сверьте с фото' : money(adjustment.amount)}</span>
          </p>)}
        </details>}
        {draft.length > 250 && <p className={app.errorBox} role="alert">За один раз можно добавить до 250 позиций. Уберите лишние строки.</p>}
        {saveFailed && <div className={app.between}>
          <p className={app.errorBox} role="alert">{error || 'Не удалось добавить позиции. Черновик сохранён.'}</p>
          <RefreshButton label="Обновить чек" busy={busy} onClick={() => void onReload()} />
        </div>}
      </>}
    </main>
    <footer className={app.bottom}>
      {step === 'photos' ? <>
        <button className={app.primary} type="button" disabled={locked || !photos.length || !!working} onClick={() => void recognize()}>
          {working || (photos.length ? `Распознать · ${photos.length} фото` : 'Распознать')}
        </button>
        <span className={s.srOnly} role="status">{working}</span>
      </> : <button className={app.primary} type="button"
        disabled={locked || busy || Boolean(edit) || !valid || (needsAcknowledgement && !acceptDifference)}
        onClick={() => void save()}>{busy ? 'Сохраняем…' : `Добавить в чек · ${draft.length}`}</button>}
    </footer>
  </div>;
}
