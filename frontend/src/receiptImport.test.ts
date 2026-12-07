import { describe, expect, it } from 'vitest';
import { assembleImport, draftWithOverallAdjustment, reconcilesDifference, toImportItem, type RecognizedPhoto } from './receiptImport';

const pizza = { name: 'Пицца', quantity: 1, unitAmount: 85000, warning: null };
const beer = { name: 'Пиво', quantity: 2, unitAmount: 32000, warning: null };
const fries = { name: 'Картофель', quantity: 1, unitAmount: 25000, warning: null };
function photo(id: string, items: RecognizedPhoto['items'], total: number | null = null) {
  return { id, result: { items, total, hasReceiptEvidence: total !== null } };
}

describe('receipt photo import', () => {
  it('merges a confirmed overlap and keeps the source of each line', () => {
    const draft = assembleImport([
      photo('first', [fries, pizza, beer]),
      photo('last', [pizza, beer, fries], 199000),
    ]);
    expect(draft.rows.map(row => row.name)).toEqual(['Картофель', 'Пицца', 'Пиво', 'Картофель']);
    expect(draft.rows.map(row => row.photoId)).toEqual(['first', 'first', 'first', 'last']);
    expect(draft.total).toBe(199000);
    expect(draft.hasReceiptEvidence).toBe(true);
  });

  it('flags a single duplicate for review rather than removing a possible purchase', () => {
    const draft = assembleImport([photo('first', [pizza, beer]), photo('last', [beer, fries], 238000)]);
    expect(draft.rows).toHaveLength(4);
    expect(draft.rows[2].warning).toMatch(/повторяется/);
  });

  it('requires a price and prepares the line amount in integer kopecks', () => {
    const [row] = assembleImport([photo('first', [{ ...beer, unitAmount: null }])]).rows;
    expect(toImportItem(row)).toBeNull();
    expect(toImportItem({ ...row, price: '320,01', byPortion: true })).toEqual({
      name: 'Пиво', quantity: 2, amount: 64002, byPortion: true,
      purchaseQuantity: 2, purchaseUnit: null, purchaseUnitAmount: 32001,
    });
  });

  it('defaults to portions for both a single item and a multiple quantity', () => {
    const [single, multiple] = assembleImport([photo('first', [pizza, beer])]).rows;
    expect(toImportItem(single)).toMatchObject({ quantity: 1, byPortion: true });
    expect(toImportItem(multiple)).toMatchObject({ quantity: 2, byPortion: true });
    expect(toImportItem({ ...single, byPortion: false })).toMatchObject({ quantity: 1, byPortion: false });
  });

  it('keeps a fractional purchase and the printed amount independent of portions', () => {
    const [row] = assembleImport([photo('first', [{
      name: 'Яблоки', quantity: 0.42, unit: 'кг', amount: 12601, unitAmount: 30000, warning: null,
    }])]).rows;
    expect(toImportItem(row)).toMatchObject({
      amount: 12601, quantity: 1, byPortion: true, purchaseQuantity: 0.42, purchaseUnit: 'кг', purchaseUnitAmount: 30000,
    });
    expect(toImportItem({ ...row, quantity: '', price: '' })).toMatchObject({
      amount: 12601, quantity: 1, byPortion: true, purchaseQuantity: null,
    });
    expect(toImportItem({ ...row, amount: '', quantity: '0,005', price: '1,00' })).toMatchObject({ amount: 1 });
  });

  it('distributes an explicit overall adjustment with no lost kopecks', () => {
    const rows = assembleImport([photo('first', [pizza, beer, fries])]).rows;
    const items = rows.map(row => toImportItem(row)!);
    const target = 164999;
    const adjusted = draftWithOverallAdjustment(rows, items, target);
    expect(adjusted.map(row => toImportItem(row)!.amount).reduce((sum, amount) => sum + amount, 0)).toBe(target);
    expect(toImportItem(adjusted[1])?.purchaseQuantity).toBe(2);
  });

  it('preserves the chosen modes when rounding creates a conflict for identical portions', () => {
    const [single, multiple] = assembleImport([photo('first', [pizza, beer])]).rows;
    const rows = [{ ...single, byPortion: false }, multiple];
    const adjusted = draftWithOverallAdjustment(rows, rows.map(row => toImportItem(row)!), 149001);
    const [roundedSingle, roundedMultiple] = adjusted;
    expect(roundedSingle.byPortion).toBe(false);
    expect(roundedMultiple.byPortion).toBe(true);
    expect(toImportItem(roundedMultiple)).toMatchObject({ amount: 64000, byPortion: true });

    const [conflict] = draftWithOverallAdjustment([multiple], [toImportItem(multiple)!], 64001);
    expect(conflict.byPortion).toBe(true);
    expect(toImportItem(conflict)).toMatchObject({ amount: 64001, byPortion: false });
  });

  it('keeps repeated entries when the total includes both groups', () => {
    const apple = { name: 'Яблоки', quantity: .42, unit: 'кг', unitAmount: 30000, amount: 12600, warning: null };
    const card = { name: 'Бесплатная карта', quantity: 1, unitAmount: 0, amount: 0, warning: null };
    const first = photo('first', [apple, card]);
    const last = photo('last', [apple, card], 25200);
    const { rows } = assembleImport([first, last]);
    expect(rows.map(row => row.name)).toEqual(['Яблоки', 'Бесплатная карта', 'Яблоки', 'Бесплатная карта']);
    expect(rows[2].warning).toMatch(/повторяется/);
    expect(rows[3].warning).toMatch(/повторяется/);
    expect(toImportItem(rows[3])).toMatchObject({ amount: 0, byPortion: true });
  });

  it('reconciles rounding without subtracting an already included discount again', () => {
    const result = {
      ...photo('last', [], 76600).result,
      subtotal: 76648,
      printedTotal: 76600,
      qrTotal: 76600,
      adjustments: [
        { label: 'Скидка', amount: -6534, forItem: false, includedInItems: true },
        { label: 'Округление', amount: -48, forItem: false },
      ],
    };
    const draft = assembleImport([{ id: 'last', result }]);
    expect(draft.subtotal).toBe(76648);
    expect(draft.conflictingTotals).toBe(false);
    expect(reconcilesDifference(48, draft.adjustments)).toBe(true);
    expect(reconcilesDifference(6582, draft.adjustments)).toBe(false);
  });
});
it('выбирает одну согласованную категорию по снимкам и оставляет спорные позиции', () => {
  const first: RecognizedPhoto = { items: [{ name: 'Чай', quantity: 1, unitAmount: 100, warning: null }],
    total: 100, hasReceiptEvidence: true, receiptCategory: 2 };
  const photos = [{ id: 'a', result: first }, { id: 'b', result: { ...first, receiptCategory: 0 as const } }];
  expect(assembleImport(photos)).toMatchObject({ suggestedCategory: 2, categoryConflict: false });
  const mixed = assembleImport([...photos, { id: 'c', result: { ...first, receiptCategory: 3 } }]);
  expect(mixed).toMatchObject({ suggestedCategory: null, categoryConflict: true });
  expect(mixed.rows).toHaveLength(3);
  expect(assembleImport(photos.slice(1)).suggestedCategory).toBe(0);
});
