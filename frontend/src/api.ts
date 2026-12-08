import type { Item, PersonId, Assignments } from './receipt';
import type { RecognizedPhoto } from './receiptImport';
import type { ReceiptCategory } from './ReceiptCategories';

export type Receipt = {
  id: string;
  title: string;
  createdAt: string;
  myParticipantId: string | null;
  isOwner: boolean;
  isCompleted: boolean;
  isPaid: boolean;
  canSelectForOthers: boolean;
  payment?: { phone: string | null; bank: string | null; url: string | null } | null;
  category: ReceiptCategory | null;
  categorySource: 0 | 1;
  recognizedCategory: ReceiptCategory | null;
  phrase: string;
  participants: { id: PersonId; name: string; initial: string; joined: boolean; finished: boolean; isLocal: boolean }[];
  items: Item[];
  assignments: Assignments;
  result: { totals: Record<PersonId, number>; unassigned: number; total: number };
  revision: number;
  instanceId: string;
};

export class ApiError extends Error {
  constructor(message: string, public status: number, public code?: string) { super(message); }
}

async function request(path: string, method: string, body?: object, signal?: AbortSignal, timeout = 10000) {
  // Ограничиваем ожидание. При потере ответа запись могла сохраниться в базе:
  // интерфейс предложит обновить чек, а версия защитит от повторного применения.
  const form = body instanceof FormData;
  const deadline = AbortSignal.timeout(timeout);
  const response = await fetch(`/api${path}`, {
    method,
    credentials: 'same-origin',
    // Для multipart браузер сам задаёт Content-Type вместе с границей частей.
    headers: { 'X-Requested-With': 'Porovnu', ...(body && !form ? { 'Content-Type': 'application/json' } : {}) },
    body: form ? body : body ? JSON.stringify(body) : undefined,
    signal: signal ? AbortSignal.any([signal, deadline]) : deadline,
  });
  if (!response.ok) {
    if (response.status === 401 && !path.startsWith('/auth/')) window.dispatchEvent(new Event('session-expired'));
    const problem = await response.json().catch(() => null);
    const fallback = response.status === 429 ? 'Слишком много запросов. Повторите через минуту.'
      : response.status === 413 ? 'Фото слишком большое. Выберите снимок размером до 4 МБ.'
      : 'Сервер недоступен. Проверьте его запуск.';
    throw new ApiError(problem?.title ?? fallback, response.status, problem?.code);
  }
  return response;
}

export async function requestJson<T>(path: string, method = 'GET', body?: object, signal?: AbortSignal): Promise<T> {
  return (await request(path, method, body, signal)).json();
}

export type ReceiptSummary = { id: string; title: string; createdAt: string; participantCount: number; itemCount: number;
  total: number; canDelete: boolean; instanceId: string; revision: number; isCompleted: boolean; isPaid: boolean;
  category: ReceiptCategory | null };

export type ReceiptDeliveryStatus = {
  status: 'pending' | 'unavailable' | 'sent' | 'failed' | 'unlinked' | 'unknown';
  isSummary: boolean;
};
export type AdminDelivery = {
  participants: Record<string, ReceiptDeliveryStatus>;
  summary: ReceiptDeliveryStatus | null;
};

export type ReceiptPhoto = { id: string; name: string };
export const maxReceiptPhotos = 5;
export const maxReceiptPhotoBytes = 4 * 1024 * 1024;

export function receiptPhotoForm(photos: File[], payload?: object) {
  const form = new FormData();
  for (const photo of photos) form.append('photos', photo);
  if (payload) form.append('payload', JSON.stringify(payload));
  return form;
}

export async function attachReceiptPhotos(receiptId: string, photos: File[]) {
  await request(`/receipts/${encodeURIComponent(receiptId)}/photos`, 'POST', receiptPhotoForm(photos), undefined, 60_000);
}

export async function deleteReceipt(receipt: ReceiptSummary) {
  // При успешном удалении API отвечает 204 без JSON.
  await request('/receipts/' + encodeURIComponent(receipt.id), 'DELETE', {
    instanceId: receipt.instanceId, revision: receipt.revision
  });
}
export async function requestReceipt(receiptId: string, path = '', method = 'GET', body?: object, signal?: AbortSignal): Promise<Receipt> {
  const response = await request(`/receipts/${encodeURIComponent(receiptId)}${path}`, method, body, signal,
    body instanceof FormData ? 60_000 : undefined);
  return response.json();
}

export async function recognizeReceiptPhoto(receiptId: string, photo: File, signal: AbortSignal): Promise<RecognizedPhoto> {
  const form = new FormData();
  form.append('photo', photo);
  // Браузер ждёт дольше ASP.NET, чтобы получить ошибку сервера при истечении его тайм-аута OCR.
  const response = await request(`/receipts/${encodeURIComponent(receiptId)}/imports/recognize`, 'POST', form, signal, 100_000);
  return response.json();
}
