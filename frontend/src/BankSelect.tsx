import { useRef, useState } from 'react';
import { Building2, Check, ChevronDown } from 'lucide-react';
import s from './App.module.css';

// Логотипы участников СБП из справочника НСПК.
const banks = [
  { id: 'sber', name: 'Сбербанк' }, { id: 'tbank', name: 'Т-Банк' }, { id: 'alfa', name: 'Альфа-Банк' },
  { id: 'vtb', name: 'ВТБ' }, { id: 'ozon', name: 'Озон Банк' }, { id: 'wb', name: 'WB Банк' },
];

export function BankSelect({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const [custom, setCustom] = useState(!banks.some(bank => bank.name === value) && Boolean(value));
  const [open, setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const bank = !custom && banks.find(bank => bank.name === value);
  function choose(name: string, other = false) {
    setOpen(false);
    setCustom(other);
    onChange(name);
    trigger.current?.focus();
  }
  return <div className={s.bankField}>
    <label htmlFor="bank-select">Банк получателя</label>
    <div onBlur={event => {
      if (!event.currentTarget.contains(event.relatedTarget)) setOpen(false);
    }} onKeyDown={event => {
      if (event.key === 'Escape') { setOpen(false); trigger.current?.focus(); }
    }}>
      <button ref={trigger} id="bank-select" className={s.bankSelect} type="button" aria-expanded={open}
        aria-controls="bank-options" onClick={() => setOpen(!open)}>
        {bank && <img src={`/banks/${bank.id}.png`} alt="" />}<span className={s.grow}>{custom ? 'Другой банк' : value || 'Выберите банк'}</span><ChevronDown />
      </button>
      <div id="bank-options" className={s.bankOptions} hidden={!open}>
        {banks.map(bank => <button key={bank.id} type="button" aria-pressed={!custom && value === bank.name}
          onClick={() => choose(bank.name)}><img src={`/banks/${bank.id}.png`} alt="" />{bank.name}{!custom && value === bank.name && <Check />}</button>)}
        <button type="button" aria-pressed={custom} onClick={() => choose(custom ? value : '', true)}><Building2 />Другой банк</button>
        <button type="button" onClick={() => choose('')}>Не указывать</button>
      </div>
    </div>
    {custom && <input aria-label="Название другого банка" maxLength={100} value={value}
      placeholder="Название банка" onChange={event => onChange(event.target.value)} />}
  </div>;
}
