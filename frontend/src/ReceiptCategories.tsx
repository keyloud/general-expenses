import { useEffect, useRef, useState } from 'react';
import { Beer, ChevronDown, PartyPopper, Plane, ScanLine, ShoppingCart, Utensils, Wrench } from 'lucide-react';
import s from './App.module.css';

export type ReceiptCategory = 0 | 1 | 2 | 3 | 4 | 5 | 6;
export type CategorySelection = { category: ReceiptCategory | null };

const categories = {
  0: { label: 'Другое', icon: null },
  1: { label: 'Рестораны и кафе', icon: Utensils },
  2: { label: 'Покупки', icon: ShoppingCart },
  3: { label: 'Бары и вечеринки', icon: Beer },
  4: { label: 'Путешествия', icon: Plane },
  5: { label: 'Дом и ремонт', icon: Wrench },
  6: { label: 'Мероприятия', icon: PartyPopper },
} as const;
const categoryOrder: ReceiptCategory[] = [1, 2, 3, 4, 5, 6, 0];

export const categoryName = (category: ReceiptCategory | null | undefined) => categories[category ?? 0].label;

function CategoryIcon({ value }: { value?: ReceiptCategory | null }) {
  const Icon = value == null ? ScanLine : categories[value].icon;
  return Icon ? <Icon aria-hidden="true" /> : <img src="/brand/icon.png" alt="" />;
}

export function CategoryTag({ value }: { value?: ReceiptCategory | null }) {
  return <span className={s.categoryTag}><CategoryIcon value={value ?? 0} />{categoryName(value)}</span>;
}

export function CategoryPicker({ value, automaticCategory, onChange, help, disabled }: {
  value: ReceiptCategory | null; automaticCategory?: ReceiptCategory | null;
  onChange: (value: ReceiptCategory | null) => void; help?: string; disabled?: boolean;
}) {
  return <label className={s.categoryPicker}>
    <span>Категория</span>
    <span className={s.categoryControl}>
      <span className={s.categoryIcon}><CategoryIcon value={value ?? automaticCategory} /></span>
      <select value={value ?? ''} disabled={disabled} onChange={event => {
        onChange(event.target.value === '' ? null : Number(event.target.value) as ReceiptCategory);
      }}>
        <option value="">{automaticCategory == null ? 'Автоматически' : `${categoryName(automaticCategory)} · автоматически`}</option>
        {categoryOrder.map(category => <option key={category} value={category}>{categoryName(category)}</option>)}
      </select>
      <ChevronDown className={s.categoryChevron} aria-hidden="true" />
    </span>
    {help && <small>{help}</small>}
  </label>;
}

export function CategoryDialog({ value, automaticCategory, busy, error, onSave, onClose }: {
  value: ReceiptCategory | null; automaticCategory?: ReceiptCategory | null; busy: boolean;
  error: string; onSave: (value: ReceiptCategory | null) => Promise<boolean>; onClose: () => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const [selected, setSelected] = useState(value);
  useEffect(() => {
    const element = dialog.current!;
    element.showModal();
    return () => element.close();
  }, []);
  return <dialog ref={dialog} className={s.removeDialog} aria-labelledby="category-dialog-title"
    onCancel={event => { event.preventDefault(); if (!busy) onClose(); }}>
    <h2 id="category-dialog-title">Изменить категорию</h2>
    <CategoryPicker value={selected} automaticCategory={automaticCategory} onChange={setSelected} disabled={busy}
      help={selected === null && automaticCategory == null ? 'Определим категорию при распознавании чека' : undefined} />
    {error && <p className={s.error} role="alert">{error}</p>}
    <div><button type="button" className={s.cancelEdit} disabled={busy} onClick={onClose}>Отмена</button>
      <button type="button" className={s.primary} disabled={busy || selected === value}
        onClick={async () => { if (await onSave(selected)) onClose(); }}>Сохранить</button></div>
  </dialog>;
}
