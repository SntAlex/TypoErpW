# TypoErp: текущее состояние

## Этап

Каркас приложения, общие правила имён и чистые правила товара готовы.

## Текущая задача

Нет задачи InProgress. T003 завершена.

## Следующее действие

T004 — Ready: контракт Storage, FakeStorage и контрактные тесты с внедрением сбоев.

## Реализовано

- TypoErp.slnx: Domain, Application, Infrastructure, Web; SDK 10.0.402 в Compose.
- Русский Interactive Server / MudBlazor; закреплённые пакеты и lock-файлы.
- JSON-логи, стартовая валидация App/Storage, `/health` (liveness).
- Domain/Names: NFC/invariant-нормализация, переносимые имена, лимиты символов/UTF-8,
  полного пути, 200/60; русские диагностики. Application: план имён и коллизии без I/O.
- Domain/Products: артикул, формат, категория, классификация файлов, служебные файлы,
  признаки обложек, валидность структуры/тега/вместимости и переданных конфликтов.
- Невалидный результат сохраняет файлы и все причины; обложки необязательны.
- Единый xUnit/VSTest-проект; Docker check: tool restore, locked restore,
  Release build, CSharpier check, тесты без E2E. CSharpier 1.3.0.

## Реальные проверки

- T003: 52 тестовых случая правил товара, 0 failed / 0 skipped.
- После тестов: tool restore и CSharpier format (24 файла), exit 0.
- Итоговый Docker check: exit 0, Release build — 0 warnings/errors,
  CSharpier check — 24 файла, 129 passed / 0 failed / 0 skipped.
- Команды и TRX: [T003](tasks/T003.md); самостоятельное review: [REVIEW-004](reviews/REVIEW-004.md).
- История имён: [T002](tasks/T002.md), [T025](tasks/T025.md), [REVIEW-003](reviews/REVIEW-003.md).
- Единицы длины и границы правил путей: [ADR-001](decisions/ADR-001.md).

## Ограничения

- Сохраняемая модель товара, EF Core/миграции и авторизация ещё отсутствуют.
- Fake — только настройка; контракт и адаптер появятся в T004.
- Правила товара не читают файлы: число активных товаров и конфликты передаёт сценарий.
- Чтение .typoerp.json, резервации SKU, физические операции и UI — последующие задачи.
- Опции Domain пока не привязаны к Web; настоящие товары не подключены.
- LocalStorage и проверка Windows/Linux — T018. Health не проверяет БД/Storage.
- Data Protection keys пока не сохраняются вне контейнера (учесть в T006).
- E2E, нагрузка и production-развёртывание отложены по backlog.
- Все изменяющие действия с Git выполняет владелец.

## Открытые вопросы

Спорных бизнес-вопросов и препятствий для начала T004 нет.
