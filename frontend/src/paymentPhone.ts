export function normalizePaymentPhone(value: string) {
  const compact = value.trim().replace(/[ ()\u00a0\u202f-]/g, '');
  const match = /^(?:\+?7|8)?(9[0-9]{9})$/.exec(compact);
  return match ? '+7' + match[1] : null;
}

export function formatPaymentPhone(phone: string) {
  return phone.replace(/^\+7([0-9]{3})([0-9]{3})([0-9]{2})([0-9]{2})$/, '+7 ($1) $2-$3-$4');
}
