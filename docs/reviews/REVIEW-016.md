# REVIEW-016. Самостоятельное review исправления F004 / T029

Дата: 2026-10-21. Основание: HEAD `d5ead9a`, текущий diff T029.

## Область

Изучены R002/R020/R021, A001/A002/A011/A012, REVIEW-015, карточки T029/T028/T006;
FirstAdministratorSetup, AccessServices, AccessDbContext/миграция/snapshot,
Employee/AccessAuditRecord, Application-контракт, AdministratorSetupTests и
проверка тестовой БД. Просмотрен полный текущий diff, включая документацию.

## Вывод

F004 устранён: UserManager.NormalizeName вызывается до CreateAsync, длина ключа
сверяется с существующим лимитом 256. Ввод не обрезается и правила идентичности
не меняются. Отказ использует существующую транзакцию и RejectAsync, оставляет
один InvalidInput без сотрудника, логина и пароля. Повторный корректный запрос
разрешён. Проверка первоначальной настройки остаётся под advisory lock перед
валидацией; конкурентность, повторный bootstrap и атомарность аудита сохранены.
Новых подтверждённых дефектов в области задачи нет.

## Проверки

Команды и полные имена TRX сохранены в [T029](../tasks/T029.md).

- До исправления три новых регрессии: exit 1, **1 failed / 2 passed / 0 skipped**;
  F004 воспроизведён на реальной тестовой PostgreSQL с SQLSTATE 22001.
- После исправления целевые AdministratorSetup и AccessContextsAreScoped:
  exit 0, **24 passed / 0 failed / 0 skipped**.
- После тестов выполнены tool restore и CSharpier format через web-контейнер:
  exit 0, 47 файлов.
- `docker compose run --rm check`: exit 0; locked restore, Release build
  **0 warnings / 0 errors**, CSharpier check **47 файлов**,
  **238 passed / 0 failed / 0 skipped**.
- Новые регрессии проверяют 128 U+0958 и 256 ASCII-букв (ключ 256), отказ для
  129 U+0958 (ключ 258), русские сообщения, состояние БД/аудита и успешный retry.
- Fixture допускает только ConnectionStrings__TestDatabase с проверенными
  настройками и фактическими current_database()/current_user до изменения БД.
  Рабочая БД и реальные товары не использовались.

- После финализации документации DocumentationTests: exit 0, **2 passed /
  0 failed / 0 skipped**. `git diff --check` — exit 0, state — 60 строк.

## Ограничения

Это review исправления bootstrap, не повторный обзор всего проекта.
HTTP-вход/выход, права, сотрудники и Data Protection остаются T006.
Успешный интерактивный CLI через реальный TTY, E2E, production, Windows/macOS,
нагрузка и crash recovery в T029 не проверялись. Недоступность БД по-прежнему
не позволяет сохранить аудит; новых обещаний по этому сценарию нет.

## Связанные задачи

T029 Done; критерии T028 восстановлены, T028 повторно Done; T006 Ready.
T007/T023 Planned. Новые задачи исправления не нужны.
Бизнес-правила и архитектурные решения не менялись; документация реализации обновлена.
