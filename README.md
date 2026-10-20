# TypoErp

Внутренняя система типографии.

Первый этап: каталог товаров.
Сборка и маркетплейсы разрабатываются после каталога.

## Документы

- AGENTS.md — правила работы агента.
- docs/requirements.md — принятые требования.
- docs/architecture.md — архитектурные ограничения.
- docs/backlog.md — задачи и зависимости.
- docs/state.md — краткое текущее состояние.
- docs/tasks/ — карточки и история задач.
- docs/decisions/ — технические решения.
- docs/reviews/ — результаты review.

## Среда

Codex CLI работает на хосте.
Приложение и PostgreSQL работают в Docker Compose.
.NET SDK на хосте не требуется.

Рабочий .env создаётся локально и не хранится в Git.
Каталог .dev содержит локальные данные и также не хранится в Git.

Начальная реализация использует FakeStorage.
Настоящие товары к среде разработки не подключаются.

## Подготовка и запуск

Нужны Docker Engine и Docker Compose v2.
При первом запуске создайте `.env` по `.env.example`, замените оба значения
паролей и задайте DEV_UID/DEV_GID своего пользователя (`id -u`, `id -g`).
Создайте локальный каталог `mkdir -p .dev/storage`.
Не подключайте каталог настоящих товаров.

Версии: SDK 10.0.402 (global.json и Compose), runtime 10.0.13,
MudBlazor 9.11.0, Npgsql/EF provider 10.0.3, EF Core 10.0.13. Пакеты закреплены lock-файлами.

Проверить конфигурацию без вывода секретов:

    docker compose config --quiet

Проверить SDK:

    docker compose run --rm --no-deps web dotnet --info

Запустить приложение и рабочую БД:

    docker compose up -d web

Адрес приложения:

    http://localhost:8080

На главной — пустая русская страница каталога. `/health` проверяет жизнеспособность
процесса и отвечает `Healthy`; доступность БД и Storage он пока не проверяет.
Blazor работает в Interactive Server, стили и скрипты MudBlazor поставляются локально.

Проверить сборку, форматирование и тесты без E2E:

    docker compose run --rm check

`check` восстанавливает локальные инструменты, выполняет locked restore, Release-сборку,
проверку CSharpier и VSTest-тесты из `tests/TypoErp.Tests`. Отсутствие тестового проекта или выбранных
тестов считается ошибкой. TRX-отчёты находятся в `.dev/results`.
Проверяются HTTP-страницы, настройки, документация и реальная тестовая PostgreSQL.
Тесты читают только `ConnectionStrings__TestDatabase`, до подключения проверяют
хост `db-test`, базу и пользователя `typoerp_test`, затем проверяют идентичность
на сервере. Рабочая строка `ConnectionStrings__App` тестами БД не используется.

После реализации кода и его тестирования запустите форматирование из корня проекта:

    docker compose run --rm --no-deps web dotnet tool restore
    docker compose run --rm --no-deps web dotnet csharpier format .

Затем выполните итоговый `docker compose run --rm check`.
Для отдельной проверки без изменения файлов:

    docker compose run --rm --no-deps web dotnet csharpier check .

CSharpier 1.3.0 закреплён в `dotnet-tools.json` и форматирует C# и поддерживаемые
XML-файлы (в том числе проекты и solution). Razor, JS и CSS он не форматирует.
Используются стандартные правила; `.gitignore` исключает `.dev`, bin и obj.
Подключение следует [официальной инструкции](https://csharpier.com/docs/Installation).

Настройки `ConnectionStrings:App` и `Storage` валидируются при запуске.
Сейчас допустим только поставщик `Fake`; адаптер реализован и подключён как singleton.
Данные FakeStorage живут в памяти до уничтожения экземпляра; LocalStorage — будущая T018.
Строки подключения задаются окружением; логи приложения выводятся в JSON.

Посмотреть логи:

    docker compose logs --tail=100 web

Следить за логами:

    docker compose logs -f web

Остановить контейнеры:

    docker compose --profile checks down

Не добавлять --volumes или -v: рабочая БД должна сохраняться.

## Модель и миграции каталога

Модель `Infrastructure/Catalog` и начальная миграция хранятся в репозитории.
Web регистрирует `IDbContextFactory<CatalogDbContext>`; каждый сценарий создаёт
и освобождает собственный контекст. Запуск Web не применяет миграции автоматически.
Решения о кандидатах конфликтов и резервациях — [ADR-003](docs/decisions/ADR-003.md).

После изменения модели сгенерировать миграцию без подключения к БД:

    docker compose run --rm --no-deps web dotnet tool restore
    docker compose run --rm --no-deps web dotnet ef migrations add Название --project src/TypoErp.Infrastructure --output-dir Catalog/Migrations

Явно применить миграции к dev-БД (после её запуска):

    docker compose run --rm --no-deps web bash -ec 'dotnet ef database update --project src/TypoErp.Infrastructure --connection "$ConnectionStrings__App"'

Строка берётся из окружения контейнера. Не подставляйте пароль вручную в команду
и не выводите его. В T005 эта команда к dev-БД не запускалась.
Интеграционные тесты самостоятельно применяют/откатывают миграции только в
проверенной `typoerp_test`; они не доказывают сохранность после уничтожения контейнера.

## PostgreSQL в DBeaver

Host: localhost
Port: 55432
Database: typoerp_dev
User: typoerp
Password: значение POSTGRES_PASSWORD из локального .env

Тестовая БД наружу не опубликована.

## Работа с агентом

Каждый новый запуск codex с новым заданием может начинать новый разговор.
Не требуется переносить историю предыдущего разговора.

Примеры поручений:

- Давай дальше по docs/backlog.md.
- Сначала обсудим новую задачу: ...
- Требование изменилось: ... Актуализируй документы и задачи.
- Исправь баг: ...
- Сделай review текущих изменений без исправления кода.
- Проверь весь реализованный каталог на соответствие требованиям.

Агент автоматически обновляет документы.
Все изменяющие действия с Git и GitHub выполняет владелец проекта.

## Ограничения текущего окружения

Compose предназначен для локальной разработки.
Порты доступны только через localhost.

Установка на сервер, публикация в локальной сети,
production HTTPS и эксплуатационная конфигурация отложены.

E2E и нагрузочные проверки добавляются соответствующими задачами.
Успех обычной команды check не означает, что выполнены E2E
и нагрузочное тестирование.