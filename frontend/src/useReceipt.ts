import { HubConnectionBuilder, HubConnectionState } from '@microsoft/signalr';
import { useEffect, useRef, useState } from 'react';
import { ApiError, receiptPhotoForm, requestReceipt, type Receipt } from './api';

// Ответ на запись и фоновый GET могут прийти в любом порядке.
function latest(previous: Receipt | null, next: Receipt) {
  if (previous?.instanceId !== next.instanceId || !previous) return next;
  return previous.revision > next.revision ? previous : next;
}

export function useReceipt(receiptId: string) {
  const [receipt, setReceipt] = useState<Receipt | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [live, setLive] = useState(false);
  // Ref блокирует второй запрос сразу, ещё до следующей отрисовки React.
  const inFlight = useRef(false);
  const removed = useRef(false);

  async function perform(path = '', method = 'GET', data?: object, photos?: File[]): Promise<boolean> {
    if (inFlight.current) return false;
    inFlight.current = true;
    setBusy(true);
    setError('');
    try {
      const payload = {
        ...data, revision: receipt?.revision, instanceId: receipt?.instanceId,
      };
      const body = method === 'GET' ? undefined : photos ? receiptPhotoForm(photos, payload) : payload;
      const next = await requestReceipt(receiptId, path, method, body);
      // Список, участники и итог заменяются вместе одним подтверждённым снимком сервера.
      if (!removed.current) setReceipt(previous => latest(previous, next));
      return true;
    } catch (cause) {
      const message = cause instanceof ApiError ? cause.message : 'Нет связи с сервером.';
      setError(cause instanceof ApiError && cause.status < 500 ? message : `${message} Обновите чек перед повтором. Введённые данные сохранены.`);
      return false;
    } finally {
      inFlight.current = false;
      setBusy(false);
    }
  }

  // Начальная загрузка. Повторный вызов эффекта в StrictMode отсечёт inFlight.
  useEffect(() => { void perform(); }, []);
  const loaded = receipt !== null;
  useEffect(() => {
    if (!loaded) return;
    const controller = new AbortController();
    const connection = new HubConnectionBuilder()
      .withUrl('/hubs/receipts')
      .withAutomaticReconnect()
      .build();
    let reading = false;
    let refreshPending = false;
    let watching = false;

    async function refresh() {
      refreshPending = true;
      if (reading) return;
      reading = true;
      try {
        // Если во время GET пришёл ещё один сигнал, дочитаем снимок после ответа.
        while (refreshPending && !controller.signal.aborted && !removed.current) {
          refreshPending = false;
          try {
            const next = await requestReceipt(receiptId, '', 'GET', undefined, controller.signal);
            if (!controller.signal.aborted) setReceipt(previous => latest(previous, next));
          } catch (cause) {
            if (controller.signal.aborted) return;
            if (cause instanceof ApiError && cause.status === 404) {
              removed.current = true;
              setReceipt(null);
              setError('Счёт больше недоступен.');
            }
          }
        }
      }
      finally { reading = false; }
    }

    async function subscribe() {
      try {
        await connection.invoke('Watch', receiptId);
        if (controller.signal.aborted) return;
        watching = true;
        setLive(true);
        // Пока соединение открывалось, могли появиться изменения. После переподключения
        // нужно заново вступить в группу и перечитать чек.
        void refresh();
      } catch {
        await connection.stop();
      }
    }

    async function connect() {
      if (controller.signal.aborted || connection.state !== HubConnectionState.Disconnected) return;
      try { await connection.start(); }
      catch { return; } // Следующий фоновый цикл повторит начальное подключение.
      if (!controller.signal.aborted) await subscribe();
    }

    function disconnected() {
      watching = false;
      if (!controller.signal.aborted) setLive(false);
    }

    connection.on('ReceiptChanged', () => void refresh());
    connection.onreconnecting(disconnected);
    connection.onclose(disconnected);
    connection.onreconnected(subscribe);
    void connect();

    // У некоторых клиентов соединение может быть недоступно. Пока оно прервано,
    // сохраняем прежнее обновление раз в шесть секунд.
    const timer = window.setInterval(() => {
      if (watching || document.hidden) return;
      void refresh();
      void connect();
    }, 6000);
    function onVisible() {
      if (document.hidden) return;
      void refresh();
      void connect();
    }
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      controller.abort();
      clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisible);
      void connection.stop();
    };
  }, [receiptId, loaded]);
  return { receipt, busy, error, live, perform };
}
