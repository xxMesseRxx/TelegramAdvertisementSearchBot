# TelegramAdvertisementSearchBot

Userbot (MTProto, WTelegramClient) под реальным аккаунтом: слушает выбранные группы и пересылает
подходящие по тексту посты на другой аккаунт.

## Запуск
1. Получи `api_id` / `api_hash` на https://my.telegram.org/apps (под аккаунтом-наблюдателем).
2. Скопируй `appsettings.Local.example.json` -> `appsettings.Local.json` и заполни (файл в .gitignore).
3. `dotnet run --project TelegramAdvertisementSearchBot` — при первом запуске введи код из Telegram (и 2FA).
   Сессия сохранится в `session.dat` (не коммитить, не передавать).

## Настройки (appsettings.json / appsettings.Local.json)
- `Target` — кому пересылать: `@username`, телефон (из контактов) или `me` (Избранное).
- `SourceChats` — названия / `@username` / id чатов; пусто = все группы и каналы аккаунта.
- `Include` — пост подходит, если есть ЛЮБОЕ из слов (пусто = всё). `re:` в начале = регулярка.
- `Exclude` — если есть ЛЮБОЕ из слов, пост отбрасывается.

Если в группе запрещена пересылка, отправляется копия текста со ссылкой на пост.
