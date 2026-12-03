import { useRef, useState, type FormEvent } from 'react';
import { quantityLabel, type Item } from './receipt';
import { parsePrice } from './price';
import { ScreenTitle } from './ui';
import s from './App.module.css';

type Props = {
  onAdd: (name: string, amount: number, quantity: number, byPortion: boolean) => Promise<boolean>;
  initialItem?: Item;
  onCancel: () => void;
  busy: boolean;
  locked: boolean;
  error: string;
};

export function AddItemForm({ onAdd, initialItem, onCancel, busy, locked, error }: Props) {
  const [name, setName] = useState(initialItem?.name ?? '');
  const [quantity, setQuantity] = useState(String(initialItem?.quantity ?? 1));
  const [byPortion, setByPortion] = useState(initialItem?.byPortion ?? false);
  const [price, setPrice] = useState(initialItem ? (initialItem.amount / initialItem.quantity / 100).toFixed(2).replace('.', ',') : '');
  const [fieldError, setFieldError] = useState<{ field: 'name' | 'price' | 'quantity'; text: string }>();
  const nameInput = useRef<HTMLInputElement>(null);
  const priceInput = useRef<HTMLInputElement>(null);
  const quantityInput = useRef<HTMLInputElement>(null);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || locked) return;
    const trimmedName = name.trim();
    const amount = parsePrice(price, initialItem?.isImported ? 0 : 1);
    const count = Number(quantity);
    if (!trimmedName) {
      setFieldError({ field: 'name', text: 'Введите название позиции.' });
      nameInput.current?.focus();
    } else if (amount === null) {
      setFieldError({ field: 'price', text: 'Введите цену до 1 000 000 ₽ с точностью до копейки.' });
      priceInput.current?.focus();
    } else if (!Number.isInteger(count) || count < 1 || count > 999 || count * amount > 100_000_000) {
      setFieldError({ field: 'quantity', text: 'Допустимо от 1 до 999 порций и до 1 000 000 ₽ за строку.' });
      quantityInput.current?.focus();
    } else {
      setFieldError(undefined);
      await onAdd(trimmedName, amount * count, count, byPortion);
    }
  }

  return <form className={s.screen} onSubmit={submit} noValidate>
    <main className={s.page}>
      <ScreenTitle title={initialItem ? 'Изменить позицию' : 'Новая позиция'} onBack={busy ? undefined : onCancel} />
      {error && <p className={s.errorBox} role="alert">{error}</p>}
      {locked && <p className={s.errorBox} role="alert">Позиция сейчас недоступна для редактирования.</p>}
      <fieldset className={`${s.card} ${s.fields}`} disabled={busy || locked}>
        <label>Название<input ref={nameInput} value={name} maxLength={100} placeholder="Например, чизкейк"
          aria-invalid={fieldError?.field === 'name'} onChange={event => { setName(event.target.value); setFieldError(undefined); }} /></label>
        {initialItem?.isImported && <small>{quantityLabel(initialItem)}</small>}
        <div className={s.fieldRow}>
          <label>{initialItem?.isImported ? 'Порции' : 'Количество'}<input ref={quantityInput} inputMode="numeric"
            type="number" min="1" max="999" step="1" value={quantity} aria-invalid={fieldError?.field === 'quantity'}
            onChange={event => { setQuantity(event.target.value); setFieldError(undefined); }} /></label>
          <label>{initialItem?.isImported ? 'Цена порции, ₽' : 'Цена за ед., ₽'}<input ref={priceInput} value={price}
            inputMode="decimal" maxLength={16} placeholder="350,00" aria-invalid={fieldError?.field === 'price'}
            onChange={event => { setPrice(event.target.value); setFieldError(undefined); }} /></label>
        </div>
        <label>Режим распределения<select value={byPortion ? 'portions' : 'equal'}
          onChange={event => setByPortion(event.target.value === 'portions')}>
          <option value="equal">Поровну между выбравшими</option><option value="portions">По порциям</option>
        </select></label>
        {fieldError && <p className={s.error} role="alert">{fieldError.text}</p>}
      </fieldset>
    </main>
    <footer className={s.bottom}>
      <button className={s.primary} type="submit" disabled={busy || locked}>{busy ? 'Сохраняем…' : 'Сохранить'}</button>
    </footer>
  </form>;
}
