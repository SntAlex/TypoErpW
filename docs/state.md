# TypoErp: текущее состояние

## Этап

Каркас, правила имён/товара и Storage/FakeStorage готовы. F002 исправлен в T026.

## Текущая задача

Нет задачи InProgress. T026 завершена, T004 повторно закрыта.
Самостоятельное review: [REVIEW-007](reviews/REVIEW-007.md).
Отдельное review diff: [REVIEW-008](reviews/REVIEW-008.md), новых дефектов нет.

## Следующее действие

T005 — Ready: модель PostgreSQL, миграции, постоянные ID, резервации и метаданные.

## Реализовано

- Solution: Domain, Application, Infrastructure, Web; .NET SDK 10.0.402 в Compose.
- Русский Interactive Server / MudBlazor, JSON-логи, валидация конфигурации, liveness.
- Domain/Names и Application: переносимые имена, нормализация, планы без I/O, коллизии.
- Domain/Products: артикул/формат, категория, файлы/обложки, диагностики валидности.
- Application/Storage: относительные ключи, отдельные области, метаданные,
  обход, потоки, создание без перезаписи, удаление файла/пустого каталога.
- Infrastructure/FakeStorage: singleton, лимиты содержимого, внедрение сбоев;
  общий контракт. Исходные пути потомков согласованы с сохранёнными именами родителей.

## Реальные проверки

- T026: до исправления 6 регрессий воспроизвели F002 (exit 1).
- После исправления: 51 Storage-тест passed / 0 failed / 0 skipped, exit 0.
- Tool restore и CSharpier format — exit 0; отформатировано 29 файлов.
- Итоговый `docker compose run --rm check` — exit 0: Release build без предупреждений
  и ошибок, CSharpier check — 29 файлов, 180 passed / 0 failed / 0 skipped,
  включая отдельную тестовую PostgreSQL.
- После обновления документов: DocumentationTests — 2 passed / 0 failed / 0 skipped;
  `git diff --check` — exit 0.
- Команды, TRX и результаты: [T026](tasks/T026.md), [REVIEW-007](reviews/REVIEW-007.md).
- REVIEW-008: сверены TRX; 10 дополнительных диагностических проверок — exit 0.
- Проверки review: CSharpier — 29 файлов; DocumentationTests — 2 passed, exit 0.
- Гарантии Storage: [ADR-002](decisions/ADR-002.md); имена: [ADR-001](decisions/ADR-001.md).

## Ограничения

- Fake теряет данные при уничтожении экземпляра; 16 МиБ/файл, 64 МиБ содержимого
  по умолчанию; метаданные, временные буферы и удерживаемые потоки требуют памяти сверх этого.
- EF Core, модель/миграции, авторизация, права и аренда ещё не реализованы.
- Правила товара не читают файлы; вместимость/конфликты передаёт Application.
- Синхронизация/identity-файл — T008, хэши — T009, журнал/восстановление — T010.
- Опции Domain пока не привязаны к Web; настоящие товары не подключены.
- LocalStorage, физические корни/ссылки и Windows/Linux — T018; health — только liveness.
- Data Protection keys пока не сохраняются вне контейнера (учесть в T006).
- E2E, нагрузка и production-развёртывание отложены по backlog.
- Все изменяющие действия с Git выполняет владелец.

## Открытые вопросы

Новых спорных бизнес-вопросов нет.
