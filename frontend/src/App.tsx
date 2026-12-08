import { useEffect, useState } from 'react';
import { BrowserJoinPage, JoinPage, SharedJoinPage, sharedInviteToken } from './Invitations';
import { ReceiptPage } from './ReceiptPage';
import { CreateReceiptPage, ReceiptsPage } from './ReceiptsPage';

// Hash хранит выбранный счёт в URL. Для двух экранов достаточно браузерной
// навигации: работают прямые ссылки, перезагрузка и кнопки «Назад»/«Вперёд».
export function App({ profileName, adminMode, guest, telegramLinked }: {
  profileName: string; adminMode: boolean; guest: boolean; telegramLinked: boolean
}) {
  const [hash, setHash] = useState(window.location.hash);
  useEffect(() => {
    const navigate = () => { setHash(window.location.hash); window.scrollTo(0, 0); };
    window.addEventListener('hashchange', navigate);
    return () => window.removeEventListener('hashchange', navigate);
  }, []);
  // При первом запуске Telegram передаёт параметры Mini App во фрагменте URL.
  const launchedByTelegram = new URLSearchParams(hash.slice(1)).has('tgWebAppData');
  if (!hash || hash === '#' || hash === '#/' || launchedByTelegram || hash === '#/new' && guest)
    return <ReceiptsPage guest={guest} />;
  if (hash === '#/new') return <CreateReceiptPage profileName={profileName} />;
  const invite = /^#\/invite\/([a-f0-9]{48})$/.exec(hash);
  if (invite) return <JoinPage key={invite[1]} token={invite[1]} />;
  const shared = hash.startsWith('#/join/') ? hash.slice(7) : '';
  if (sharedInviteToken.test(shared)) return window.Telegram?.WebApp.initData
    ? <SharedJoinPage key={shared + ':' + adminMode} token={shared} adminMode={adminMode} />
    : <BrowserJoinPage key={shared} token={shared} telegramLinked={telegramLinked} />;
  const match = /^#\/receipts\/([a-zA-Z0-9-]+)$/.exec(hash);
  // key создаёт новое состояние для нового счёта: выбор и формы не «переезжают» между счетами.
  if (match) return <ReceiptPage key={match[1]} receiptId={match[1]} adminMode={adminMode} />;
  return <main style={{padding:32}}><h1>Страница не найдена</h1><a href="#/">Вернуться к счетам</a></main>;
}
