# REVIEW-023. Самостоятельное review исправления T033/F006

Дата: 2026-10-21. Область — изменения T033 в существующей рабочей папке;
незакоммиченные изменения T031/T032/T006 сохранены.

## Изученные требования и код

AGENTS.md, R002/R020/R021, A011/A012, карточка T033 и REVIEW-022;
AccessDenied.razor, App.razor, AccountLayout.razor, MainLayout.razor,
Routes.razor, AccountEndpoints.cs, EmployeeAuthenticationTests.cs,
TestDatabase.Validate и общий AccessDatabase fixture.

Проверены отсутствие business policy у действия выхода, статический SSR,
существующие HTTP/CSRF/аудит, актуальный отзыв прав и изоляция test-БД.
Существенного нового архитектурного решения нет; ADR-005 сохраняется.

## Вывод по исправлению

F006 устранён: `AccessDenied.razor` предоставляет аутентифицированному сотруднику
русскую POST-форму с AntiforgeryToken независимо от View/ManageEmployees.
ExcludeFromInteractiveRouting выбирает статический SSR через существующий
App.PageRenderMode; отправка формы изменяет cookie обычным HTTP-запросом.
AuthorizeView ограничивает отображение формы по аутентификации без назначения
новых прав. Сам endpoint сохраняет RequireAuthorization, CSRF и аудит.
Изменений Domain/Application/Infrastructure, схемы БД и бизнес-правил нет.

Регрессия использует реальный HTML формы отказа и её CSRF, затем отправляет
HTTP POST. Два случая: права отсутствовали при входе / оба права отозваны после
успешного доступа к защищённым страницам. Проверены очистка cookie,
SignOut/Succeeded нужного сотрудника, переходы на вход, запрет GET и неверного
CSRF без SignOut и без потери сессии. Прежние тесты покрывают самостоятельные
права и другие границы входа/выхода. Новых подтверждённых дефектов не обнаружено.

## Выполненные проверки

- Red: две новые регрессии до исправления — exit 1, 0 passed / 2 failed /
  0 skipped, обе из-за отсутствия формы выхода.
- Green: EmployeeAuthenticationTests — exit 0, 23 passed / 0 failed / 0 skipped.
- После тестирования tool restore и CSharpier format — exit 0, 61 файл.
- Итоговый `docker compose run --rm check` — exit 0, 312 passed / 0 failed /
  0 skipped; Release build 0 warnings / 0 errors, CSharpier check — 61 файл.
- После финализации документов DocumentationTests — exit 0, 2 passed / 0 failed /
  0 skipped; `git diff --check` — exit 0.
- Команды и TRX red/green сохранены в [T033](../tasks/T033.md).

## Ограничения

Проверен реальный SSR/HTTP через WebApplicationFactory с PostgreSQL test-БД.
Браузерные клики, интерактивный routing/живой SignalR не проверялись; страница
отказа использует статический SSR, интерактивного решения в T033 нет.
Известное отсутствие рассылки logout старым circuits и прочие ограничения
ADR-005 остаются прежними. Рабочая БД и реальные товары не использовались.
Полное повторное статическое review всего проекта не выполнялось.

## Связанные задачи

T033 Done: F006 из REVIEW-022 исправлен. Итоговый check подтвердил прежние
критерии; T031/T032/T006 повторно Done, T007 Ready — следующая задача;
T023 Planned — итоговое review. Новых задач исправления нет.
