import { expect, test } from 'vitest';
import { receiptPhrase } from './receipt';

test('фирменная фраза закреплена за счётом', () => {
  expect(receiptPhrase('demo')).toBe('Вместе вкуснее. Поровну проще.');
  expect(receiptPhrase('1')).toBe('Собрались вместе — рассчитались честно.');
  expect(receiptPhrase('2')).toBe('Хороший вечер. Честный счёт.');
});
