import { useEffect, useId, useRef, useState, type ButtonHTMLAttributes, type ReactNode } from 'react';
import { ArrowLeft, EllipsisVertical, RefreshCw } from 'lucide-react';
import s from './App.module.css';

export function IconButton({ label, className = '', ...props }: ButtonHTMLAttributes<HTMLButtonElement> & { label: string }) {
  return <button type="button" className={`${s.icon} ${className}`} aria-label={label} title={label} {...props} />;
}

export function RefreshButton({ label, busy, onClick }: { label: string; busy: boolean; onClick: () => void }) {
  return <IconButton label={label} disabled={busy} aria-busy={busy} onClick={onClick}>
    <RefreshCw className={busy ? s.spinning : undefined} />
  </IconButton>;
}

export function ScreenTitle({ title, detail, onBack, action }: { title: string; detail?: string; onBack?: () => void; action?: ReactNode }) {
  return <div className={s.row}>
    {onBack && <IconButton label="Назад" onClick={onBack}><ArrowLeft /></IconButton>}
    <div className={s.grow}><h1>{title}</h1>{detail && <small>{detail}</small>}</div>
    {action}
  </div>;
}

export function Actions({ label, trigger, children }: { label: string; trigger?: ReactNode; children: (close: () => void) => ReactNode }) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const menu = useRef<HTMLDivElement>(null);
  const triggerButton = useRef<HTMLButtonElement>(null);
  function close(focus = true) {
    setOpen(false);
    if (focus) triggerButton.current?.focus();
  }
  useEffect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => {
      if (!menu.current?.contains(event.target as Node)) close(false);
    };
    document.addEventListener('pointerdown', outside);
    return () => document.removeEventListener('pointerdown', outside);
  }, [open]);
  return <div className={s.actions} data-open={open} ref={menu} onBlur={event => {
    if (!event.currentTarget.contains(event.relatedTarget)) close(false);
  }} onKeyDown={event => { if (open && event.key === 'Escape') close(); }}>
    <button type="button" className={s.icon} ref={triggerButton} aria-label={label} title={label}
      aria-controls={id} aria-expanded={open} onClick={() => setOpen(!open)}>{trigger ?? <EllipsisVertical />}</button>
    <div className={s.actionList} id={id} hidden={!open}>{children(() => close())}</div>
  </div>;
}
