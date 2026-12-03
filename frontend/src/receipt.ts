// Формат данных интерфейса. Демочек и окончательные расчёты теперь находятся в C#.
// Участники теперь создаются для конкретного счёта и получают собственные ID.
export type PersonId = string;
export type Item = { id: string; name: string; detail: string; amount: number; quantity: number;
  byPortion: boolean; counts: Record<string, number> | null;
  purchaseQuantity?: number | null; purchaseUnit?: string | null; purchaseUnitAmount?: number | null; isImported?: boolean };
export type Assignments = Record<string, PersonId[]>;

// В интерфейсе только форматируем полученные копейки, не пересчитывая доли участников.
export const money = (amount: number) => new Intl.NumberFormat('ru-RU', {
  style: 'currency', currency: 'RUB', maximumFractionDigits: amount % 100 ? 2 : 0,
}).format(amount / 100);

export function quantityLabel(item: Item) {
  if (!item.isImported)
    return item.quantity + ' × ' + money(item.amount / item.quantity);
  const quantity = item.purchaseQuantity?.toLocaleString('ru-RU', { maximumFractionDigits: 6 });
  const measure = [quantity ?? 'Количество не указано', item.purchaseUnit].filter(Boolean).join(' ');
  const price = item.purchaseUnitAmount == null ? '' : money(item.purchaseUnitAmount) + ' за ед.';
  return [measure, price].filter(Boolean).join(' · ');
}

// Этот набор закреплён за существующими счетами. Расширение требует новой версии с датой начала.
const receiptPhrases = [
  'Вместе вкуснее. Поровну проще.',
  'Хороший вечер. Честный счёт.',
  'Каждому своё. Всем удобно.',
  'Делим счёт, а не дружбу.',
  'Собрались вместе — рассчитались честно.',
  'Без споров. Без калькулятора. Поровну.',
  'Ваш вечер — наши расчёты.',
  'Общий счёт. Личный комфорт.',
  'Распределили быстро. Отдохнули спокойно.',
  'Чек один — решения у каждого свои.',
] as const;

export function receiptPhrase(id: string) {
  if (id === 'demo') return receiptPhrases[0];
  let hash = 2166136261;
  for (const char of id) hash = Math.imul(hash ^ char.charCodeAt(0), 16777619);
  return receiptPhrases[(hash >>> 0) % receiptPhrases.length];
}
