# REVIEW-071. Самостоятельное review T070

## Область

Текущие изменения T070: восстановление сохранённых Running-проходов SHA-256,
барьер запуска host, UI-сообщение, PostgreSQL/host/HTTP-тесты и документация.
Изучены R014/R015/R020, A006/A009, ADR-016/ADR-017 и карточки T009/T010/T070.
Это review одной законченной подзадачи, не повторный обзор всего проекта.

## Изученный код

- Application: ICatalogVerificationRecovery и существующие контракты проходов/аренды.
- Infrastructure: CatalogVerificationRecovery, регистрация AddCatalogSynchronization,
  сохранение прогресса/итога в CatalogContentVerification и модель VerificationRuns.
- Web: CatalogVerificationRecoveryStartup, Program, worker и CatalogVerificationRunStatus.
- Тесты: RecoveryTests/RecoveryStartupTests, ConfigurationTests,
  EmployeeAuthenticationTests и CatalogVerificationRunStatusTests.

## Подтверждённые результаты

- UPDATE затрагивает только Running; один SQL-запрос не допускает частичного
  восстановления набора. Ошибка не подавляется; повтор не меняет терминальные записи.
- ID/режим/начало/прогресс сохраняются, ложного Completed/Result нет.
- Файловые хэши/доверие и IStorage не меняются; нет новых файловых операций.
- Lifecycle StartingAsync предшествует всем StartAsync, включая конкурентный
  запуск. Отказ/отмена блокируют запуск сервисов. Режим --create-admin не затронут.
- Старый токен после создания нового координатора требует сверки; новая аренда
  продолжает первичный проход по Verified, полный проход выполняет новые чтения.
- Проверка конфигурации с несуществующим адресом БД явно подменяет только recovery;
  реальный startup проверен через WebApplicationFactory и TestDatabase.
- HTTP-тесты Identity получили явную fixture каталога, независимую от порядка тестов.
- Устаревшее пояснение Running в UI исправлено. Сырые исключения не выводятся.
- Подтверждённых замечаний, требующих исправлений или новых задач, нет.

## Выполненные проверки

- Целевой набор recovery/конфигурации: 25 passed, exit 0.
- Расширенный набор recovery/конфигурации/HTTP Identity: 52 passed, exit 0.
- UI последнего прохода: 16 passed, exit 0.
- После тестов tool restore: exit 0; CSharpier format: 147 файлов, exit 0.
- `docker compose run --rm check` — 1053 passed / 0 failed / 0 skipped, exit 0;
  Release build 0 warnings / 0 errors, CSharpier check 147 файлов.
  TRX: `.dev/results/_2e1c52f615ac_2026-10-22_12_15_19_net10.0.trx`.
- После итогового оформления: DocumentationTests — 2 passed, exit 0;
  `git diff --check` — exit 0.
- Команды и TRX-каталоги сохранены в T070. Только проверенная TestDatabase/FakeStorage.

## Ограничения

- Авария моделируется сохранённым Running при настоящих файловых контрольных
  точках; отдельного kill процесса, браузерного E2E и нагрузки не было.
- Протокол рассчитан на один процесс; recovery вызывается только до писателей.
- Не восстанавливаются ещё не сохранённые запросы в памяти host. Ручной полный
  проход не продолжается автоматически с прежней сессией/арендой.
- Журнал файловых изменений и staging остаются T010. Работа с реальными товарами,
  рабочей БД и Docker volumes не выполнялась; новых миграций нет.

## Связанные задачи

T070 Done; T010 Ready — оставшаяся реализация журнала/staging/повтора.
