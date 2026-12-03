import { expect, test } from 'vitest';
import { formatPaymentPhone, normalizePaymentPhone } from './paymentPhone';

test.each(['+79991234567', '89991234567', '79991234567', '9991234567', '+7 (999) 123-45-67', '+7 999 123-45-67'])(
  'приводит %j к E.164', value => expect(normalizePaymentPhone(value)).toBe('+79991234567'));

test.each(['', '8912', '+7 777 123-45-67', '+1 999 123-45-67', '99912345678', '9abc123456', '---'])(
  'отклоняет %j', value => expect(normalizePaymentPhone(value)).toBeNull());

test('показывает номер после заполнения', () => expect(formatPaymentPhone('+79991234567')).toBe('+7 (999) 123-45-67'));
