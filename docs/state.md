# TypoErp: текущее состояние

## Этап

Реализованы каркас, правила каталога, FakeStorage, PostgreSQL, Identity,
серверные права/сотрудники и резервирование аренды. Следующий этап — координатор.

## Текущая задача

Нет InProgress. [REVIEW-026](reviews/REVIEW-026.md) проверило текущий diff T034:
подтверждённых дефектов и новых задач исправления нет; код/штатные тесты не менялись.
[T034](tasks/T034.md) Done, T007 Ready; решение — [ADR-008](decisions/ADR-008.md).

## Следующее действие

[T007](tasks/T007.md) Ready — координатор операций, автоматический heartbeat,
безопасное административное освобождение и UI. T008/T010/T023 — Planned.

## Реализовано

- Solution: Domain, Application, Infrastructure, Web; .NET SDK 10.0.402 в Compose.
- Русский Interactive Server / MudBlazor, JSON-логи, конфигурация и liveness.
- Domain/Application: правила имён и товара, планы без I/O; Application/Storage,
  FakeStorage с лимитами и внедрением сбоев. LocalStorage ещё нет.
- Catalog: EF Core 10.0.13/Npgsql 10.0.3, UUID, миграция, конфликты/резервации SKU,
  категории/форматы, теги и метаданные файлов.
- Access: Identity 10.0.13, схема/миграции, явный --create-admin, атомарный аудит.
- HTTP-вход/POST-выход с CSRF, постоянные Data Protection keys.
- Cookie проверяется по БД на каждом запросе; circuit — каждые 30 секунд.
- Шесть актуальных прав через IEmployeeAccess и аудит Access.*; главная требует View.
- /employees: PostgreSQL-пагинация, CRUD/права/пароль/отключение, версия формы,
  короткий scope и актуальный ManageEmployees; транзакция изменений и аудита.
- Страница отказа — статический SSR; форма выхода не требует business policy.
- ICatalogLeaseReservations: singleton-строка access, SELECT FOR UPDATE,
  clock_timestamp после ожидания, поколения/UUID, актуальные права и сессия,
  heartbeat/обычное освобождение, атомарный аудит, параметры 300/30 секунд.
- Новая миграция access: 20261021125912_CatalogLeaseReservation.
- Миграции/создание администратора не выполняются при старте.

## Реальные проверки

- REVIEW-026: `docker compose run --rm check` — exit 0, **344 passed / 0 failed /
  0 skipped**, Release build 0 warnings / 0 errors; CSharpier check — 67 файлов.
- Диагностика ожидания, отмены, отзыва доступа, аудита и конкуренции — 22 passed.
- Команды, TRX, ограничения и финальные проверки документов — REVIEW-026.
- После тестирования T034 tool restore / CSharpier format — exit 0, 67 файлов.
- Решения — ADR-001–ADR-008; бизнес-правила не менялись.
- Рабочая БД, реальные товары и изменяющие Git-команды не использовались.

## Ограничения

- Резервирование не разрешает запись без успешной сверки T008 и координатора T007.
- Удержание аренды операцией, force и UI ещё не реализованы; восстановление — T010.
- Возобновление резерва проверено токеном и новым provider, без убийства процесса.
- Будущие Application-операции сами проверяют права; policy этого не заменяет.
- Выход очищает cookie без рассылки старым circuits; реестра сессий нет.
- Браузерный E2E/SignalR, bUnit, реальный TTY и пересоздание Docker не проверены.
- Синхронизация/хэши, CRUD/таблица/теги/ZIP/корзина/LocalStorage — будущие задачи.
- Domain-опции не привязаны к Web; Fake в памяти; health — только liveness.
- Нагрузка, crash recovery, production и несколько экземпляров не проверены.
