import { StrictMode } from 'react';
import '@fontsource/ibm-plex-mono/400.css';
import '@fontsource/ibm-plex-mono/700.css';
import { createRoot } from 'react-dom/client';
import { App } from './App';
import { AuthGate } from './AuthGate';
createRoot(document.getElementById('root')!).render(<StrictMode>
  <AuthGate>{(user, adminMode) => <App profileName={user.name || user.username || ''} adminMode={adminMode}
    guest={user.isGuest} telegramLinked={user.telegramNotifications} />}</AuthGate>
</StrictMode>);
