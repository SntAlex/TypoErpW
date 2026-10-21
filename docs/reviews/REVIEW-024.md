# REVIEW-024. Текущие изменения входа, прав и управления сотрудниками

Дата: 2026-10-21. База сравнения — HEAD `2ddd395` (T030).
Проверены tracked diff и новые файлы T031/T032/T006/T033.
Review выполнено по поручению владельца без исправления исходников и штатных тестов.

## Область и основание

Изучены AGENTS.md, state/backlog, R002/R020/R021, A001/A002/A011/A012,
карточки T006/T028/T031/T032/T033, ADR-004–ADR-007 и REVIEW-022/023.
Состав изменений установлен через `git status --short`, `git diff --stat`,
`git diff`, `git log`; новые файлы прочитаны отдельно, поскольку обычный diff
их не показывает. InProgress-задач на начало review нет.

Код и конфигурация:

- Application: IEmployeeAuthentication, IEmployeeAccess, IEmployeeManagement и DTO.
- Infrastructure/Access: регистрация DI, EmployeeAuthentication, EmployeeAccess,
  EmployeeManagement; используемые Employee/AccessDbContext, bootstrap и русские
  ошибки Identity. Схема и миграции не изменены текущим diff.
- Web: Program, AccountEndpoints, SessionPrincipal, authentication state provider,
  permission handler, App/Routes, layouts, Home/Login/AccessDenied/Employees,
  code-behind сотрудников, RedirectToLogin и CSS.
- Compose/README, новые тесты аутентификации/прав/сотрудников, изменения
  ConfigurationTests/AdministratorSetupTests; изоляция TestDatabase/fixture.

## Подтверждённые замечания

Новых подтверждённых дефектов реализации не обнаружено. Задач исправления
не зарегистрировано; F006 остаётся исправленным в T033.

Обнаружена несогласованная запись документации: в текущих критериях T006
оставался незакрытый флажок HTTP-выхода и текст об открытом F006, хотя журнал,
код и регрессии T033 подтверждают исправление. Критерий актуализирован в этом
review; история REVIEW-022 и прежних проверок сохранена. Нового требования нет.

## Результаты анализа

- Аутентификация и изменения cookie проходят через HTTP; обе POST-операции
  проверяют antiforgery. Пароль проверяет Identity. Введённые данные не включены
  в аудит; отказ входа имеет единый русский текст. Redirect остаётся локальным.
- SessionPrincipal проверяет форму сессии и срок; cookie/circuit используют
  актуальные IsEnabled/security stamp. Permission handler не требует БД для
  анонимного challenge и не доверяет правам из principal. Каждая Application-
  операция сотрудников повторно проверяет ManageEmployees.
- Singleton-сервисы прав/сотрудников содержат фабрику scopes, а не DbContext.
  Управление сотрудниками захватывает общую с bootstrap advisory lock до
  проверки доступа. После ожидания учитывается уже завершившийся отзыв прав.
- ConcurrencyStamp защищает update/delete устаревшей формы. Изменения сотрудника,
  промежуточные сохранения пароля, claims и успешный аудит покрыты транзакцией.
  Отказ откатывает изменения, затем сохраняет результат отдельно; ошибки аудита
  прерывают операцию. Проверен также откат после уже выполненной смены пароля.
- Список запрашивается через PostgreSQL, ограничен 50 записями и имеет стабильный
  порядок; права загружаются для показанных сотрудников. Числовые SLO пока не заданы.
- Выход со страницы отказа доступен без View/ManageEmployees: статический SSR,
  AuthorizeView по аутентификации и существующий POST endpoint с CSRF/аудитом.
  Регрессии проверяют отсутствие прав при входе и их отзыв в действующей cookie.
- Новых правил о последнем администраторе, запрете самоизменения или зависимости
  между шестью правами не вводилось. Аренда каталога остаётся T007.

## Выполненные проверки

1. `docker compose run --rm check` — **exit 0**: tool restore и locked restore,
   Release build **0 warnings / 0 errors**, CSharpier check **61 файл**,
   **312 passed / 0 failed / 0 skipped**. TRX:
   `.dev/results/_69ce40dad610_2026-10-21_12_43_09_net10.0.trx`.
   Вывод сохранён в `.dev/review024/check.log`.
   Первый запуск без доступа к Docker socket завершился exit 1 до проверок;
   успешный повтор выполнен с разрешением.
2. Отдельная диагностика вне исходников/штатных тестов:
   `docker compose run --rm --entrypoint bash check -ec 'dotnet restore .dev/review024/Probe.csproj --locked-mode && dotnet run --project .dev/review024/Probe.csproj -c Release --no-restore'`
   — **exit 0, 17 успешных / 0 неуспешных проверок**.
   Проверены смена только пароля и отзыв старого principal, отказ старого пароля,
   откат логина/состояния/прав/версии при слабом пароле, сохранение прежней сессии
   после отказа, откат пароля/stamp/прав при сбое Employees.Update-аудита,
   ожидание advisory lock и отказ создания после конкурентного отзыва права
   с сохранением аудита и без создания сотрудника.
   Исходник и вывод: `.dev/review024/Program.cs`, `.dev/review024/probe.log`.
   Диагностика сначала валидирует ConnectionStrings__TestDatabase, затем проверяет
   `current_database()/current_user`; допускаются только db-test/typoerp_test.
3. После актуализации Markdown выполнены DocumentationTests, `git diff --check`
   и контроль неизменности исходников; результаты ниже.

`format` не запускался: реализация и штатные тесты не менялись, их форматирование
подтверждено CSharpier check. После изменений только Markdown полный check
не повторяется. Рабочая БД, реальные товары, Docker volumes и изменяющие
Git-команды не использовались.

## Ограничения покрытия

Проверка текущего diff не является полным повторным review всего каталога.
Domain/FakeStorage/постоянная модель каталога проверены штатным набором тестов;
отдельный повторный статический проход по ним не выполнялся.
HTTP/SSR проверяются через WebApplicationFactory и настоящую test PostgreSQL.
Браузерные клики, bUnit, Playwright и живой SignalR/circuit не проверены.
Дополнительная диагностика вызывает Application и проверяет серверную сессию;
она не является браузерным тестом смены пароля.
Нет новых проверок реального TTY, пересоздания Docker, нагрузки, crash recovery
и production. Известное отсутствие рассылки logout старым circuits описано
ADR-005; реестр сессий не добавлен. UI/E2E/нагрузка и будущие операции каталога
остаются в backlog. Успех check не подтверждает эти непроверенные области.

## Связанные задачи и следующий шаг

T033/T031/T032/T006 сохраняют Done; новых задач исправления нет.
Карточки дополнены результатом независимого review, требования и архитектура
изменений не требуют. T007 Ready — следующая задача; T023 Planned.

## Итоговая проверка документов

- `docker compose run --rm --entrypoint bash check -ec 'dotnet test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-build --no-restore --settings tests.runsettings --filter FullyQualifiedName~DocumentationTests --logger trx --results-directory /workspace/.dev/results'`
  — **exit 0, 2 passed / 0 failed / 0 skipped**. Проверены статусы, зависимости
  и локальные ссылки. TRX:
  `.dev/results/_d2a5a124566b_2026-10-21_12_48_10_net10.0.trx`.
- `git diff --check` — **exit 0**; docs/state.md — **59 строк**.
- Контроль SHA-256 всего состава src/tests без bin/obj, включая новые файлы:
  **86 файлов**, до диагностики и после сохранения документов — одинаковый
  `b860964e3761510794e005e20616c266f5e9858ff160eff8a6e5f06e7a76d6b3`.
  Реализация и штатные тесты сохранены без изменений review.
