import { useEffect, useRef } from 'react';
import s from './App.module.css';

const dateFormat = new Intl.DateTimeFormat('ru-RU', { day: '2-digit', month: '2-digit', year: '2-digit' });

export function ReceiptMeta({ id, createdAt }: { id: string; createdAt: string }) {
  return <div className={s.paperMeta}>
    <span title={id}>Чек № {id.slice(0, 6).toUpperCase()}</span>
    <time dateTime={createdAt}>{dateFormat.format(new Date(createdAt))}</time>
  </div>;
}

export function ReceiptStamp({ paid }: { paid: boolean }) {
  const stamp = useRef<HTMLSpanElement>(null);
  const previous = useRef(paid);
  useEffect(() => {
    if (paid && previous.current === false && !window.matchMedia('(prefers-reduced-motion: reduce)').matches)
      stamp.current?.classList.add(s.stampFresh);
    previous.current = paid;
  }, [paid]);
  return <span ref={stamp} className={s.stamp} data-paid={paid}
    onAnimationEnd={event => event.currentTarget.classList.remove(s.stampFresh)}>
    {paid ? 'Оплачен' : 'В процессе'}
  </span>;
}
