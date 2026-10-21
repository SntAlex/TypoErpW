# TypoErp: текущее состояние

## Этап

Реализованы каркас, правила каталога, FakeStorage, модель PostgreSQL и Identity/bootstrap.
Следующий этап — вход, сотрудники и серверные права.

## Текущая задача

Нет задачи InProgress. [T030](tasks/T030.md) Done: F005 устранён.
[REVIEW-018](reviews/REVIEW-018.md) подтвердило исправление;
[T028](tasks/T028.md) повторно Done, [T029](tasks/T029.md) Done.

## Следующее действие

[T006](tasks/T006.md) Ready — вход/выход, сотрудники, серверные права и аудит доступа.
T007 ждёт T006; T023 — итоговое review после реализации каталога.

## Реализовано

- Solution: Domain, Application, Infrastructure, Web; .NET SDK 10.0.402 в Compose.
- Русский Interactive Server / MudBlazor, JSON-логи, валидация конфигурации, liveness.
- Domain/Application: переносимые имена, нормализация, планы без I/O, правила товара.
- Application/Storage и FakeStorage: ключи, потоки, обход, лимиты и внедрение сбоев.
- Infrastructure/Catalog: EF Core 10.0.13/Npgsql provider 10.0.3, миграция, UUID,
  кандидаты конфликтов, резервации SKU, категории/форматы, теги и метаданные файлов.
- Infrastructure/Access: ASP.NET Core Identity 10.0.13, отдельные схема/миграции,
  сотрудники и аудит. Явный `--create-admin` со скрытым паролем и транзакционной
  защитой от повторного/конкурентного bootstrap; запуск HTTP не создаёт администратора.
- Контексты короткие: фабрика Catalog и отдельный scope для Access.
  Миграции не применяются при старте; команды с явным `--context` — README.

## Реальные проверки

- T030: `docker compose run --rm check` — exit 0; Release build без предупреждений;
  CSharpier check — 47 файлов; 244 passed / 0 failed / 0 skipped.
- До исправления три регрессии U+FFFE/U+D800/U+DC00 упали с ArgumentException;
  после — русский InvalidInput, один аудит без логина/пароля, успешная новая попытка.
- Целевые AdministratorSetupTests — 27 passed; допустимые U+FFFF/U+FFFD/парный
  суррогат, кириллица и границы нормализованного ключа 256/258 сохранены.
- Проверены миграции/snapshot Catalog/Access, ограничения/резервации, пароль Identity,
  6 конкурирующих bootstrap-запросов, повтор, откат при сбое аудита, CLI-отказы/scope.
- Решения: [ADR-001](decisions/ADR-001.md), [ADR-002](decisions/ADR-002.md),
  [ADR-003](decisions/ADR-003.md), [ADR-004](decisions/ADR-004.md).
- Рабочая БД, реальные товары и изменяющие Git-команды не использовались.

## Ограничения

- Вход/выход, управление сотрудниками и проверки прав ещё не реализованы — T006.
  Data Protection keys пока не сохраняются вне контейнера; исправить в T006.
- Успешный интерактивный ввод CLI вручную не проходился; создание проверено через
  Application/Identity на PostgreSQL, скрытый ввод — review, отказы CLI — тестами.
- Аренда — T007; синхронизация/identity-файл — T008; SHA-256 — T009;
  журнал/восстановление — T010; CRUD, таблица, теги, ZIP, корзина как UI — далее.
- Domain-опции не привязаны к Web; Fake хранит данные в памяти и имеет лимиты.
- LocalStorage/физические корни/ссылки/Windows/Linux — T018; health — только liveness.
- E2E, нагрузка, crash recovery PostgreSQL и production остаются в backlog.
