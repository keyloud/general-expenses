import { useEffect, useRef, useState, type ChangeEvent } from 'react';
import { Camera, Download, ImageOff } from 'lucide-react';
import {
  ApiError, attachReceiptPhotos, maxReceiptPhotoBytes, maxReceiptPhotos, requestJson,
  type Receipt, type ReceiptPhoto,
} from './api';
import s from './App.module.css';
import styles from './ReceiptPhotoImport.module.css';

function AttachedPhoto({ url, name }: { url: string; name: string }) {
  const [unavailable, setUnavailable] = useState(false);
  const [expanded, setExpanded] = useState(false);
  return <article className={styles.attachedPhoto}>
    <div className={s.row}>
      <button className={styles.tinyPreview} type="button" disabled={unavailable}
        aria-label={`${expanded ? 'Свернуть' : 'Увеличить'} фото «${name}»`} aria-expanded={expanded}
        onClick={() => setExpanded(!expanded)}>
        {unavailable ? <ImageOff /> : <img alt="" src={url} loading="lazy" onError={() => setUnavailable(true)} />}
      </button>
      <div className={s.stack}><strong>{name}</strong>
        {unavailable && <small>Предпросмотр недоступен. Скачайте оригинал.</small>}</div>
      <a className={s.icon} href={url} download={name} aria-label={`Скачать «${name}»`}><Download /></a>
    </div>
    {expanded && !unavailable && <div className={styles.preview}><img src={url} alt={name} /></div>}
  </article>;
}

export function ReceiptPhotos({ receipt }: { receipt: Receipt }) {
  const [photos, setPhotos] = useState<ReceiptPhoto[] | null>(null);
  const [error, setError] = useState('');
  const [uploadError, setUploadError] = useState('');
  const [uploading, setUploading] = useState(false);
  const [refresh, setRefresh] = useState(0);
  const input = useRef<HTMLInputElement>(null);
  const path = `/receipts/${encodeURIComponent(receipt.id)}/photos`;
  useEffect(() => {
    const controller = new AbortController();
    requestJson<ReceiptPhoto[]>(path, 'GET', undefined, controller.signal).then(result => {
      if (controller.signal.aborted) return;
      setPhotos(result);
      setError('');
    }).catch(() => {
      if (!controller.signal.aborted) setError('Не удалось загрузить фотографии.');
    });
    return () => controller.abort();
    // Снимок чека обновляется и по событиям SignalR, и при ручном обновлении.
  }, [path, receipt, refresh]);

  async function upload(event: ChangeEvent<HTMLInputElement>) {
    const selected = Array.from(event.target.files ?? []);
    event.target.value = '';
    if (!selected.length || uploading) return;
    if (selected.length > maxReceiptPhotos) {
      setUploadError('За один раз можно прикрепить до пяти фотографий.');
      return;
    }
    if (selected.some(photo => photo.size < 12 || photo.size > maxReceiptPhotoBytes)) {
      setUploadError('Выберите фотографии размером до 4 МБ каждая.');
      return;
    }
    setUploading(true);
    setUploadError('');
    try {
      await attachReceiptPhotos(receipt.id, selected);
      setRefresh(value => value + 1);
    } catch (cause) {
      setUploadError(cause instanceof ApiError ? cause.message : 'Не удалось прикрепить фото. Попробуйте ещё раз.');
    } finally { setUploading(false); }
  }

  return <section className={s.stack} aria-label="Фото чеков">
    {receipt.isOwner && <>
      <input ref={input} type="file" accept="image/*,.heic,.heif" multiple hidden onChange={upload} />
      <button type="button" disabled={uploading} className={styles.addPhoto} onClick={() => input.current?.click()}>
        <Camera /> {uploading ? 'Прикрепляем…' : 'Прикрепить фото'}
      </button>
      {uploadError && <p className={s.errorBox} role="alert">{uploadError}</p>}
    </>}
    {error && <div className={s.errorBox}><p role="alert">{error}</p>
      <button className={s.link} onClick={() => setRefresh(value => value + 1)}>Повторить</button></div>}
    {!error && photos === null && <p role="status">Загружаем фотографии…</p>}
    {!error && photos?.length === 0 && <p className={s.empty}>{receipt.items.length > 0 && receipt.items.every(item => !item.isImported)
      ? 'Позиции добавлены вручную. Фотографии к чеку пока не прикреплены.'
      : 'Фотографии к чеку пока не прикреплены.'}</p>}
    {photos?.map(photo =>
      <AttachedPhoto name={photo.name} url={`/api${path}/${encodeURIComponent(photo.id)}`} key={photo.id} />)}
  </section>;
}
