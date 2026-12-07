import { parsePrice } from './price';
import type { CategorySelection, ReceiptCategory } from './ReceiptCategories';

type RecognizedItem = { name: string; quantity: number | null; unit?: string | null; unitAmount: number | null;
  amount?: number | null; warning: string | null; discount?: number | null };
type Adjustment = { label: string; amount: number | null; forItem: boolean; includedInItems?: boolean };
export type RecognizedPhoto = { items: RecognizedItem[]; total: number | null; hasReceiptEvidence: boolean;
  adjustments?: Adjustment[]; printedTotal?: number | null; qrTotal?: number | null; warnings?: string[];
  subtotal?: number | null; receiptCategory?: ReceiptCategory };
export type ImportItem = { name: string; quantity: number; amount: number; byPortion: boolean;
  purchaseQuantity: number | null; purchaseUnit: string | null; purchaseUnitAmount: number | null };
export type ImportPayload = { importId: string; items: ImportItem[]; recognizedCategory: ReceiptCategory | null;
  categorySelection?: CategorySelection };
export type DraftItem = {
  id: string; photoId?: string; name: string; quantity: string; unit: string; price: string; amount: string;
  byPortion: boolean; warning?: string; discount?: number;
};

const nameKey = (name: string) => name.toLocaleLowerCase('ru').replace(/ё/g, 'е').replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
const priceText = (kopecks: number | null) => kopecks === null ? '' : (kopecks / 100).toFixed(2).replace('.', ',');
const recognizedAmount = (item: RecognizedItem) => item.amount === undefined
  ? multiply(String(item.quantity ?? ''), item.unitAmount) : item.amount;
const sameItem = (left: RecognizedItem, right: RecognizedItem) => {
  const amount = recognizedAmount(left);
  return amount !== null && amount === recognizedAmount(right) &&
    (left.quantity === null || right.quantity === null || left.quantity === right.quantity) &&
    (!left.unit || !right.unit || left.unit === right.unit) && nameKey(left.name) === nameKey(right.name);
};

export function assembleImport(photos: { id: string; result: RecognizedPhoto }[]) {
  const detected = photos.flatMap(({ result }) => result.receiptCategory === undefined ? [] : [result.receiptCategory]);
  const categories = [...new Set(detected.filter(category => category !== 0))];
  const categoryConflict = categories.length > 1;
  const printed = photos.map(({ result }) => result.printedTotal === undefined ? result.total : result.printedTotal)
    .filter(total => total !== null);
  const qr = photos.map(({ result }) => result.qrTotal).filter(total => total != null);
  const total = printed.at(-1) ?? qr.at(-1) ?? null;
  const conflictingTotals = new Set([...printed, ...qr]).size > 1;
  const adjustments = photos.flatMap(({ result }) => result.adjustments ?? []);
  const lines: { row: DraftItem; amount: number | null; overlap: boolean; possibleRepeat: boolean }[] = [];
  let previous: RecognizedItem[] = [];
  for (const { id, result } of photos) {
    const { items } = result;
    let overlap = 0;
    // Сравниваем только хвост и начало соседних кадров. Одиночное
    // совпадение может быть второй покупкой того же блюда, поэтому его оставляем.
    for (let length = Math.min(previous.length, items.length); length >= 2; length--) {
      if (new Set(items.slice(0, length).map(item => nameKey(item.name))).size < 2) continue;
      if (previous.slice(-length).every((item, index) => sameItem(item, items[index]))) {
        overlap = length;
        break;
      }
    }
    const ambiguous = overlap === 0 && previous.length > 0 && items.length > 0
      && nameKey(previous.at(-1)!.name) === nameKey(items[0].name);
    for (const [index, item] of items.entries()) {
      lines.push({
        row: {
          id: id + ':' + index, photoId: id, name: item.name, quantity: String(item.quantity ?? '').replace('.', ','),
          unit: item.unit ?? '', price: priceText(item.unitAmount),
          amount: priceText(item.amount ?? null), byPortion: true, warning: item.warning ?? undefined,
          discount: item.discount ?? undefined,
        },
        amount: recognizedAmount(item), overlap: index < overlap, possibleRepeat: index === 0 && ambiguous,
      });
    }
    previous = items;
  }
  const reconciles = (sum: number) => total !== null && (sum === total || reconcilesDifference(sum - total, adjustments));
  const fullSum = lines.reduce((sum, line) => sum + (line.amount ?? 0), 0);
  const withoutOverlap = lines.reduce((sum, line) => sum + (line.overlap ? 0 : (line.amount ?? 0)), 0);
  // Одинаковая группа может быть ещё одной покупкой. Снимаем перекрытие, только когда его подтверждает итог.
  const dropOverlap = !conflictingTotals && lines.every(line => line.amount !== null) &&
    !reconciles(fullSum) && reconciles(withoutOverlap);
  const rows = lines.filter(line => !line.overlap || !dropOverlap).map(({ row, overlap, possibleRepeat }) =>
    overlap || possibleRepeat ? { ...row, warning: [row.warning, 'Возможно, эта строка повторяется на соседнем фото.'].filter(Boolean).join(' ') } : row);
  return {
    rows,
    total,
    printedTotal: printed.at(-1) ?? null,
    qrTotal: qr.at(-1) ?? null,
    subtotal: photos.map(({ result }) => result.subtotal).filter(subtotal => subtotal != null).at(-1) ?? null,
    conflictingTotals,
    suggestedCategory: categoryConflict ? null : categories.at(0) ?? detected.at(0) ?? null,
    categoryConflict,
    adjustments,
    warnings: [...new Set(photos.flatMap(({ result }) => result.warnings ?? []))],
    hasReceiptEvidence: photos.some(({ result }) => result.hasReceiptEvidence),
  };
}

export function reconcilesDifference(difference: number | null, adjustments: Adjustment[]) {
  const applicable = adjustments.filter(adjustment => !adjustment.includedInItems);
  return difference !== null && difference !== 0 && applicable.length > 0 &&
    applicable.every(adjustment => adjustment.amount !== null) &&
    applicable.reduce((sum, adjustment) => sum + adjustment.amount!, 0) === -difference;
}

function quantityParts(value: string) { return /^(\d{1,9})(?:[,.](\d{1,6}))?$/.exec(value.trim()); }

function multiply(quantity: string, price: number | null): number | null {
  const parts = quantityParts(quantity);
  if (!parts || price === null) return null;
  const fraction = parts[2] ?? '';
  const scale = 10n ** BigInt(fraction.length);
  const scaledQuantity = BigInt(parts[1] + fraction);
  if (scaledQuantity === 0n) return null;
  // Округляем дробное количество × копейки один раз, без плавающей точки.
  const rounded = (scaledQuantity * BigInt(price) + scale / 2n) / scale;
  return rounded <= 100_000_000n ? Number(rounded) : null;
}

function amountFor(draft: DraftItem, unitPrice: number | null): number | null {
  return draft.amount.trim() ? parsePrice(draft.amount, 0) : multiply(draft.quantity, unitPrice);
}

function wholePortions(quantity: number | null, amount: number): number | null {
  // Дробный вес и строку без количества участник может взять целиком как одну порцию.
  const portions = quantity !== null && Number.isInteger(quantity) ? quantity : 1;
  return portions >= 1 && portions <= 999 && amount % portions === 0 ? portions : null;
}

export function toImportItem(draft: DraftItem): ImportItem | null {
  const name = draft.name.trim();
  const quantity = quantityParts(draft.quantity) ? Number(draft.quantity.replace(',', '.')) : null;
  const unitPrice = parsePrice(draft.price, 0, 10_000_000_000);
  const amount = amountFor(draft, unitPrice);
  const unit = draft.unit.trim();
  if (!name || name.length > 100 || (draft.quantity.trim() && (quantity === null || quantity <= 0)) ||
      unit.length > 16 || (draft.price.trim() && unitPrice === null) || amount === null) return null;
  const portions = wholePortions(quantity, amount);
  return { name, quantity: portions ?? 1, amount, byPortion: draft.byPortion && portions !== null,
    purchaseQuantity: quantity, purchaseUnit: unit || null, purchaseUnitAmount: unitPrice };
}

export function draftWithOverallAdjustment(rows: DraftItem[], items: ImportItem[], target: number): DraftItem[] {
  const before = BigInt(items.reduce((sum, item) => sum + item.amount, 0));
  // Распределяем итоги пропорционально, сохраняя последнюю копейку за строкой с большим остатком.
  const shares = items.map((item, index) => {
    const exact = BigInt(item.amount) * BigInt(target);
    return { index, amount: Number(exact / before), remainder: exact % before };
  });
  const rest = target - shares.reduce((sum, share) => sum + share.amount, 0);
  const largest = shares.slice().sort((a, b) => a.remainder === b.remainder ? a.index - b.index : a.remainder > b.remainder ? -1 : 1);
  for (const share of largest.slice(0, rest)) share.amount++;
  return rows.map((row, index) => ({ ...row, amount: priceText(shares[index].amount) }));
}
