# «Поровну» — контекст проекта

Telegram Mini App для разделения общего чека. Владелец создаёт счёт и добавляет позиции вручную или из фото. Участники занимают места по приглашению, выбирают блюда или порции и подтверждают свои доли. Окончательные суммы считает сервер на C#.

## Где менять код

В таблице имена серверных файлов отсчитываются от `backend/`, клиентских — от `frontend/src/`. Начинай с одной строки по задаче. Для установки и настройки окружения используй `README.md`. В нём также описаны ранние этапы проекта. Текущие HTTP-маршруты и поля сверяй с контроллером и DTO.

| Задача | С чего начать |
|---|---|
| Навигация, список и создание счетов | `main.tsx` монтирует `AuthGate.tsx` и `App.tsx`. В `App.tsx` маршруты по hash. Список и форма создания в `ReceiptsPage.tsx` → `ReceiptsController.cs` → `ReceiptStore.cs`. |
| Позиции, порции, выбор участников | `ReceiptPage.tsx` и `AddItemForm.tsx` → `useReceipt.ts` → `api.ts` → `ReceiptController.cs`. В `ReceiptStore.ChangeAsync` находятся права и транзакция, в `ReceiptState.cs` — операции над чеком, в `ReceiptCalculator.cs` — доли и округление. |
| Изменение поля API или БД | Серверные DTO в `Contracts.cs`, типы клиента в `api.ts` и `receipt.ts`. Для сохраняемого поля проверь `Data/Entities.cs`, `Data/ExpensesDbContext.cs` и оба направления в `Data/ReceiptMapping.cs`. Миграции EF лежат в `Data/Migrations/`. |
| Вход, доступ, приглашения | `Program.cs` настраивает cookie и авторизацию. В `Auth/` проверяется Telegram initData и определяется текущий пользователь. Привязка аккаунта к месту в чеке — `InvitationStore.cs`, HTTP — `InvitationsController.cs`, клиент — `Invitations.tsx`, обработка в чате — `TelegramChatBot.cs`. |
| Синхронизация вкладок и телефонов | `ReceiptHub.cs` публикует событие `ReceiptChanged` после фиксации изменения. `useReceipt.ts` перечитывает снимок по GET и учитывает его версию. При разрыве связи активная вкладка опрашивает API раз в 6 секунд. |
| Импорт фото | `ReceiptPhotoController.cs` принимает фото → `HaikuReceiptRecognizer.cs` запрашивает Claude Haiku 5.5 через Timeweb AI Gateway и сверяет итог. Схема запроса — `ReceiptRecognitionRequest.json`. Клиент проверяет черновик в `ReceiptPhotoImport.tsx` и `receiptImport.ts`. Запись — отдельный запрос `POST /api/receipts/{receiptId}/items/import`. |
| Завершение чека и сообщения | `ReceiptStore.SetFinishedAsync` проверяет подтверждения и при завершении ставит сообщения в очередь в той же транзакции. Тексты — `SettlementMessages.cs`, фоновая отправка в Telegram — `SettlementSender.cs`. |

## Правила, важные при изменениях

- `Amount` — стоимость всей строки в целых копейках. При равном делении остаток получают первые из выбравших в порядке мест. При делении по порциям `Quantity` задаёт число порций, `Counts` — сколько взял каждый. У импортированной строки `PurchaseQuantity`, `PurchaseUnit` и `PurchaseUnitAmount` отдельно описывают покупку, в том числе весовую.
- Изменения позиций передают `instanceId` и `revision` из последнего снимка. Сервер блокирует строку чека через `FOR UPDATE`, проверяет версию и фиксирует изменения. При конфликте версии возвращает 409. Для повторов создания используется `RequestId`, для импорта — `ImportId` и хеш содержимого.
- Пользователь и место участника — разные сущности. Чек виден владельцу и пользователям с привязанным местом. Владелец может выбирать и подтверждать позиции за добавленные им локальные места до их привязки. Для выбора за других участников требуется серверное право `CanSelectForOthers` и режим администратора. Изменяющие запросы к `/api` требуют заголовок `X-Requested-With: Porovnu`.
- `ReceiptDto.IsCompleted` истинно, когда есть позиции, распределена вся сумма и все участники подтвердили выбор. До завершения изменение личных строк сбрасывает подтверждение затронутого участника.

## Запуск и проверка

Команды выполняются из корня в PowerShell 7. Нужны .NET SDK 10 и Node.js 22.12+. При первой установке запусти `./scripts/Install-Database.ps1`, затем `./scripts/Start-Backend.ps1 -Migrate` и `npm --prefix frontend ci`. Миграции применяются явно.

| Цель | Команда |
|---|---|
| Локальная разработка | `./scripts/Start-Database.ps1`, затем `./scripts/Start-Backend.ps1`. В другом терминале — `npm --prefix frontend run dev`. Открыть `http://127.0.0.1:5173`. Vite проксирует API и SignalR на порт 5080. |
| Сервер | При запущенном PostgreSQL — `./scripts/Test-Backend.ps1`. Скрипт задаёт подключение для интеграционных тестов с временными БД. В `backend.Tests/` выбирай по теме: `ReceiptTests.cs`, `PostgresTests.cs`, `SettlementTests.cs`, `TelegramAuthTests.cs`, `ChatInviteTests.cs` или `ReceiptImportTests.cs`. Ответы Haiku и сверку проверяет `backend.Tests/HaikuReceiptTests.cs`. |
| Клиент | `npm --prefix frontend test` (Vitest) и `npm --prefix frontend run build` (TypeScript и Vite). |
| Распознавание фото и Telegram | Настройка ключа Timeweb описана в разделе README «Импорт позиций из фото», прямой запрос — `./scripts/Test-TimewebReceipt.ps1`. Для Telegram см. раздел «Проверка Mini App с телефона» и `scripts/Start-TelegramPreview.ps1`. |

Для поиска исходников используй `rg --files` или `rg` в нужном каталоге. В `.local/` лежат рабочая БД, ключи и локальные инструменты, в `work/` — кэши, логи и результаты сборки. Оба каталога исключены из Git.
