# REVIEW-047. Самостоятельное review T052

## Область проверки

Серверный ручной вызов структурной сверки через Application, реальный runner,
общий координатор аренды и DI Web. Требования R002,R007,R013,R015,R020,R021.
Существующие изменения T038–T051 сохранены; обзор не является review всего проекта.

## Изученные участки

- `ICatalogSynchronization`, `CatalogSynchronization`/регистрация DI, `Program.cs`.
- `ICatalogOperations`, `CatalogOperationCoordinator`: gate, готовность,
  различие ручной/автоматической сверки, heartbeat и force.
- `CatalogSynchronizationRunner`, настройки, контракт IStorage/FakeStorage;
  существующие проверки runner/координатора и новые CatalogSynchronizationTests.

## Проверки

- Первый целевой набор: 10 passed / 0 failed / 0 skipped, exit 0.
- Расширенный совместный набор: 100 passed / 0 failed / 0 skipped, exit 0;
  15 новых случаев T052. Команды и TRX — [T052](../tasks/T052.md).
- После тестов tool restore и CSharpier format: exit 0, 100 файлов.
- Итоговый `docker compose run --rm check`: exit 0; **681 passed / 0 failed /
  0 skipped**, Release build **0 warnings / 0 errors**, CSharpier check — 100 файлов.
- После обновления статусов DocumentationTests: 2 passed / 0 failed / 0 skipped,
  exit 0; ссылки и зависимости согласованы.
- `git diff --check`: exit 0.

## Выводы

Подтверждённых оставшихся дефектов в границах T052 не обнаружено.
Application не принимает от UI callback, options или путь; права и полный токен
проверяются под общим gate. Ручная сверка требует Synchronize, но не прежнюю
готовность. Отказ до callback не обращается к IStorage. При отзыве права
heartbeat отменяет операцию, финальная проверка не публикует готовность.
Реальный успех подтверждён сохранённой проекцией и разрешённым ExecuteAsync.
Сбой/отмена до Commit откатывают PostgreSQL; identity сохраняются для повтора.
Проверены сброс прежней готовности, сериализация записи и ожидание I/O при force.
DI использует существующий singleton ICatalogOperations; второй gate не создаётся.

## Ограничения и непроверенные области

- Нет браузерного E2E, живого SignalR, проверки kill процесса и LocalStorage.
- UI, автозапуск и состояние/время сверки, изменение настроек — продолжение T008.
- Поздняя потеря прав/аренды после Commit запрещает готовность; уже сохранённая
  проекция не откатывается. Нет общей транзакции Access/IStorage/Catalog.
- Один процесс; сохранённая в памяти готовность теряется при перезапуске.
- Использованы только проверенная ConnectionStrings__TestDatabase и FakeStorage;
  рабочая БД и реальные товары не использовались. Новых миграций нет.

## Связанные задачи

[T052](../tasks/T052.md) — Done; [T008](../tasks/T008.md) — оставшаяся интеграция.
Новых задач исправления нет.
