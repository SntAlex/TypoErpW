# TypoErp: текущее состояние

## Этап

T001 выполнена: запускаемый минимальный solution .NET 10 / Blazor / MudBlazor.

## Текущая задача

Нет задачи InProgress. T024 завершена: подключён и применён CSharpier.

## Следующее действие

T002 — Ready: нормализация, переносимые имена, лимиты и диагностика коллизий.

## Реализовано

- TypoErp.slnx, global.json; Domain, Application, Infrastructure, Web.
- SDK 10.0.402 в Compose; закреплённые пакеты и lock-файлы.
- Русский интерфейс Interactive Server / MudBlazor.
- JSON-логи, стартовая валидация App/Storage, `/health` (liveness).
- Единый xUnit/VSTest-проект: конфигурация, HTTP, PostgreSQL, документация.
- Docker check: tool restore, locked restore, Release build, CSharpier check, тесты без E2E.
- CSharpier 1.3.0 закреплён в dotnet-tools.json; форматирование после тестирования — в AGENTS.md.

## Реальные проверки

- SDK проверен в контейнере: 10.0.402, runtime 10.0.13.
- Финальный полный check T024: exit 0, CSharpier — 15 файлов, 22 теста без ошибок/пропусков.
- Пустой фильтр тестов: exit 1 (ожидаемый отказ).
- Dev запущен: `http://localhost:8080/` — HTTP 200; `/health` — Healthy.
- Подробности проверок: [T001](tasks/T001.md), [T024](tasks/T024.md).
- Самостоятельное review: [REVIEW-001](reviews/REVIEW-001.md).

## Ограничения

- Бизнес-логика каталога, EF Core/миграции и авторизация ещё отсутствуют.
- Fake — только настройка; контракт и адаптер появятся в T004.
- Настоящие товары не подключены; LocalStorage позже, в T018.
- Health не проверяет доступность БД и Storage.
- Data Protection keys пока не сохраняются вне контейнера (учесть в T006).
- E2E, нагрузка и production-развёртывание отложены по backlog.
- Все изменяющие действия с Git выполняет владелец.

## Открытые вопросы

Блокирующих вопросов для T002 нет.
