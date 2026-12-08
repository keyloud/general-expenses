# Развёртывание «Поровну» на Timeweb Cloud

Compose запускает `app` (ASP.NET Core 10 и собранный React), `postgres` (PostgreSQL 18) и `caddy`. У Mini App, API и SignalR один публичный origin. HTTP и HTTPS принимает Caddy. Порты PostgreSQL и ASP.NET Core доступны только в сетях Compose.

## 1. Создать VPS и подключиться

В Timeweb Cloud выберите Ubuntu 24.04 LTS на x86-64, публичный IPv4 и SSH-ключ. Стартовая конфигурация для малой нагрузки и сборки на сервере — 2 vCPU, 4 ГБ RAM и 40 ГБ NVMe. Уточняйте объём диска по размеру фотографий, базы и образов. Распознавание выполняет внешний AI Gateway, GPU на VPS не нужен. [Облачные серверы Timeweb Cloud](https://timeweb.cloud/docs/cloud-servers)

В сетевом экране Timeweb разрешите входящий TCP 22 для своего IP и TCP 80/443 для пользователей. Разрешите исходящие DNS и HTTPS для образов, ACME, Telegram и Timeweb AI Gateway. Публикуемые Docker-порты фильтруйте на сетевом экране провайдера. [Фильтрация трафика Docker](https://docs.docker.com/engine/network/packet-filtering-firewalls/)

```bash
ssh ubuntu@203.0.113.10
```

Замените пользователя и IP на значения из панели сервера. Дальше команды выполняются на VPS.

## 2. Установить Docker Engine и Compose

Подключите официальный репозиторий Docker для Ubuntu. [Инструкция Docker](https://docs.docker.com/engine/install/ubuntu/#install-using-the-apt-repository)

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl git openssl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
codename=$(. /etc/os-release && printf '%s' "$VERSION_CODENAME")
arch=$(dpkg --print-architecture)
printf 'deb [arch=%s signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu %s stable\n' \
  "$arch" "$codename" | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo systemctl enable --now docker
sudo docker compose version
```

Все три сервиса используют `restart: unless-stopped` и запускаются после перезагрузки VPS, если их не остановили вручную.

## 3. Клонировать репозиторий и заполнить `.env`

```bash
git clone https://github.com/keyloud/general-expenses.git
cd general-expenses
umask 077
cp .env.example .env
chmod 600 .env
openssl rand -hex 32
nano .env
```

Вставьте результат `openssl` в `POSTGRES_PASSWORD`. Ограничьте доступ к `.env` и его резервным копиям. Для проверки файла используйте `sudo docker compose config --quiet`, поскольку обычный вывод `config` содержит подставленные секреты.

| Переменная `.env` | Назначение |
|---|---|
| `APP_DOMAIN` | Домен приложения, например `app.example.com`. `Telegram__MiniAppUrl` автоматически становится `https://app.example.com/`. |
| `APP_IMAGE` | Локальный тег. Для релиза задавайте свой тег `porovnu:<короткий-хеш-коммита>`. |
| `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` | Параметры базы. Compose формирует `ConnectionStrings__Expenses` для хоста `postgres`. |
| `CONNECTION_STRING_EXPENSES` | Опциональная полная строка Npgsql. Если поле пустое, используется строка из настроек выше. |
| `TELEGRAM_BOT_TOKEN` | Токен существующего бота из BotFather. |
| `TELEGRAM_BOT_USERNAME` | Имя без `@`. Передаётся в `Telegram__BotUsername` и в сборку React. После изменения пересоберите образ. |
| `TELEGRAM_RUN_WORKERS` | `true` для приёма Telegram-команд и доставки итогов, `false` для изолированной проверки. |
| `TELEGRAM_ADMIN_USER_ID` | Числовой Telegram ID администратора. Пустое значение отключает это право. |
| `TELEGRAM_LOGIN_CLIENT_ID`, `TELEGRAM_LOGIN_CLIENT_SECRET` | Данные Login Widget из BotFather для входа с сайта. В Allowed URLs добавьте `https://porovnu.site` и `https://porovnu.site/signin-telegram`. [Telegram Login](https://core.telegram.org/bots/telegram-login) |
| `POSTBOX_FROM`, `POSTBOX_SMTP_USER`, `POSTBOX_SMTP_PASSWORD` | Адрес отправителя на подтверждённом домене, ID API-ключа и его секретная часть. Приложение использует STARTTLS на порту 587. [Yandex Cloud Postbox](https://yandex.cloud/ru/docs/postbox/quickstart) |
| `VK_COMMUNITY_ID`, `VK_SEND_TOKEN`, `VK_CALLBACK_SECRET`, `VK_CONFIRMATION` | ID сообщества VK, ключ доступа к сообщениям, секрет Callback API и его строка подтверждения. Укажите адрес `https://porovnu.site/api/notifications/vk/callback` и включите событие `message_new`. |
| `TIMEWEB_API_KEY` | Ключ Timeweb AI Gateway, передаваемый только в API как `Timeweb__ApiKey`. [Управление ключами Timeweb](https://timeweb.cloud/docs/ai-gateway/manage) |
| `PROXY_SUBNET`, `CADDY_PROXY_IP` | Меняйте вместе, если подсеть `172.30.96.0/28` пересекается с сетями хоста. API доверяет forwarded headers только с адреса Caddy. |

Compose задаёт `Production` и `Auth__KeysPath=/var/lib/porovnu/keys`. Ключи находятся в томе `session_keys`, поэтому cookie остаются действительными после перезапуска приложения с тем же томом. Локальный вход отключён. Cookie используют `HttpOnly`, `Secure` и `SameSite=None`.

## 4. Настроить DNS

Добавьте `A`-запись для `APP_DOMAIN` с публичным IPv4 VPS. Добавляйте `AAAA` только при доступном снаружи IPv6 для этого же VPS. Caddy выпустит и будет продлевать сертификат при корректных DNS и доступных 80/443. [Документация доменов Timeweb](https://timeweb.cloud/docs/domains) · [Автоматический HTTPS в Caddy](https://caddyserver.com/docs/automatic-https)

Для почтовых уведомлений подтвердите домен `porovnu.site` в Postbox, добавьте предложенные сервисом DNS-записи и разрешите VPS исходящее соединение к `postbox.cloud.yandex.net:587`. [Настройка Postbox](https://yandex.cloud/ru/docs/postbox/quickstart)

## 5. Собрать образ, применить миграции и запустить приложение

Для `TELEGRAM_BOT_TOKEN` нужен один получатель `getUpdates`. Перед запуском остановите локальный предпросмотр с этим токеном. При переносе с webhook согласуйте переход на polling. Используйте один экземпляр `app` для этого токена. [Telegram Bot API](https://core.telegram.org/bots/api#getupdates)

```bash
sudo docker compose config --quiet
sudo docker compose build app
sudo docker compose up -d --wait postgres
sudo docker compose run --rm --no-deps app --migrate
sudo docker compose up -d --wait
sudo docker compose ps
```

После ошибки миграции остановитесь на этом шаге. Production API проверяет наличие неприменённых миграций и запускается без демонстрационных счетов. Приложение работает от непривилегированного пользователя. Magick.NET содержит нативную сборку ImageMagick, а ZXing читает QR-коды внутри процесса .NET. [Платформы Magick.NET](https://github.com/dlemstra/Magick.NET#download-anycpu)

Том `postgres_data` монтируется в `/var/lib/postgresql`. В официальном образе 18 данные находятся в `/var/lib/postgresql/18/docker`. Данные с PostgreSQL 17 переносите через логический дамп и восстановление либо штатное обновление кластера. [Структура томов PostgreSQL](https://github.com/docker-library/docs/blob/master/postgres/README.md#pgdata)

## 6. Настроить BotFather и проверить доступность

В BotFather задайте `https://APP_DOMAIN/` для **Main Mini App** и **Menu Button**. Для меню также доступна команда `/setmenubutton`. Оставьте Same-Origin Restriction включённым и используйте один HTTPS-адрес для меню, основного приложения, API и SignalR. Откройте Mini App заново с закрытого окна Telegram, чтобы получить новые параметры запуска. [Main Mini App и Menu Button](https://core.telegram.org/bots/webapps)

```bash
curl -fsS https://app.example.com/health
sudo docker compose logs --tail=100 app postgres caddy
```

`/health` возвращает краткий статус доступности PostgreSQL. Логи каждого сервиса ротируются, до трёх файлов по 10 МБ.

Для приёмки откройте приложение из Menu Button и профиля бота, создайте счёт, распознайте фото и примите общую ссылку из второго аккаунта. Выберите позиции и убедитесь, что изменения видны во втором окне без перезагрузки. В DevTools соединение SignalR должно перейти на WebSocket через `wss://` с ответом 101. При обычном завершении проверьте персональные итоги в чате. Для «Завершить за всех» проверьте сводку в чате администратора. При `409` от `getUpdates` проверьте, где ещё запущен polling для этого токена, и нет ли активного webhook.

Лимит приложения — 4 МиБ на снимок и до пяти фото за загрузку. Caddy проксирует такие запросы и WebSocket без дополнительного ограничения. Таймаут Haiku в API составляет 90 секунд, а Mini App ждёт ответ распознавания до 100 секунд. [Проксирование WebSocket в Caddy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy#streaming)

## 7. Сделать и проверить резервную копию PostgreSQL

Храните дампы вне тома базы и переносите копии на другой хост или в приватное резервное хранилище. Выполняйте копирование регулярно и перед миграциями. [Документация `pg_dump`](https://www.postgresql.org/docs/18/app-pgdump.html)

```bash
umask 077
backup_dir="$HOME/porovnu-backups"
mkdir -p "$backup_dir"
archive="$backup_dir/porovnu-$(date -u +%Y%m%dT%H%M%SZ).dump"
sudo docker compose exec -T postgres sh -ec '
  export PGPASSWORD="$POSTGRES_PASSWORD"
  pg_dump -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc
' > "$archive.tmp" && mv "$archive.tmp" "$archive"
sudo docker compose exec -T postgres pg_restore --list < "$archive" >/dev/null
```

Для сохранения действующих сессий при переносе VPS отдельно сохраните защищённую копию тома `session_keys`. Дамп PostgreSQL ключи не содержит.

### Восстановление

Восстанавливайте дамп в **новую базу**. Текущая база остаётся доступной для проверки и отката. Используйте путь к проверенному файлу вместо примера. [Документация `pg_restore`](https://www.postgresql.org/docs/18/app-pgrestore.html)

```bash
archive="$HOME/porovnu-backups/porovnu-YYYYMMDDTHHMMSSZ.dump"
restore_db="expenses_restore_$(date -u +%Y%m%d%H%M%S)"
sudo docker compose exec -T postgres sh -ec '
  export PGPASSWORD="$POSTGRES_PASSWORD"
  createdb -h 127.0.0.1 -U "$POSTGRES_USER" "$1"
' sh "$restore_db"
sudo docker compose exec -T postgres sh -ec '
  export PGPASSWORD="$POSTGRES_PASSWORD"
  pg_restore --exit-on-error --no-owner --no-acl -h 127.0.0.1 -U "$POSTGRES_USER" -d "$1"
' sh "$restore_db" < "$archive"
```

Проверьте восстановленные данные до переключения. Затем остановите `app` и запишите имя восстановленной базы в `.env` (`POSTGRES_DB` либо полный `CONNECTION_STRING_EXPENSES`, если используете его). Запустите `sudo docker compose run --rm --no-deps app --migrate` и `sudo docker compose up -d --no-deps --wait app`. Проверьте `/health`, вход и пользовательские данные.

## 8. Обновить приложение или откатить релиз

Перед обновлением запишите текущий `APP_IMAGE`, коммит и имя базы. Сохраните прежний образ. Обновляйте по проверенному коммиту или релизному тегу.

```bash
git pull --ff-only
nano .env  # задайте новый APP_IMAGE
sudo docker compose build app
sudo docker compose stop app
```

После остановки `app` сделайте дамп по шагу 7, чтобы копия содержала последние записи. Затем примените миграции и запустите новый образ.

```bash
sudo docker compose run --rm --no-deps app --migrate
sudo docker compose up -d --no-deps --wait app
curl -fsS https://app.example.com/health
sudo docker compose logs --tail=100 app
```

Если новая схема совместима с прежним образом, верните старый `APP_IMAGE` и запустите `sudo docker compose up -d --no-deps --wait app`. При несовместимой схеме остановите приложение, восстановите предмиграционный дамп в отдельную базу и переключите старый образ на неё. Сохраните исходную базу с записями, появившимися после дампа. Команда `docker compose down -v` удаляет тома проекта и для обновления или отката не используется.

## Изолированная проверка Compose

На машине с Docker и свободными портами 80/443 создайте `.env.smoke` из примера, задайте `APP_DOMAIN=localhost`, `TELEGRAM_RUN_WORKERS=false` и отдельный `POSTGRES_PASSWORD`. Caddy для localhost использует собственный тестовый CA. Production-токен и ключ AI Gateway для проверки старта, миграций и перезапуска не нужны.

```bash
mkdir -p work
docker compose --env-file .env.smoke -p porovnu-smoke config --quiet
docker compose --env-file .env.smoke -p porovnu-smoke build app
docker compose --env-file .env.smoke -p porovnu-smoke up -d --wait postgres
docker compose --env-file .env.smoke -p porovnu-smoke run --rm --no-deps app --migrate
docker compose --env-file .env.smoke -p porovnu-smoke up -d --wait
docker compose --env-file .env.smoke -p porovnu-smoke exec -T caddy \
  cat /data/caddy/pki/authorities/local/root.crt > work/porovnu-smoke-ca.crt
curl --cacert work/porovnu-smoke-ca.crt -fsS https://localhost/health
docker compose --env-file .env.smoke -p porovnu-smoke restart postgres app caddy
docker compose --env-file .env.smoke -p porovnu-smoke up -d --wait
curl --cacert work/porovnu-smoke-ca.crt -fsS https://localhost/health
docker compose --env-file .env.smoke -p porovnu-smoke down
```

`down` в этом сценарии сохраняет тестовые тома. Для боевой проверки Telegram и Haiku выполните приёмку из шага 6 на назначенном VPS с действующим доменом.
