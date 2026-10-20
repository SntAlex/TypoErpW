# REVIEW-003. Review текущих изменений T025

Дата: 2026-10-20. Review завершено; исходный код и тесты не изменялись.

## Область проверки

Незакоммиченный diff относительно HEAD `376edaf`: PortableNameRules.cs,
NameRulesTests.cs, architecture.md, backlog.md, state.md, карточки T002 и T025.
На начало review — семь изменённых файлов; staged- и untracked-изменений нет.
Это review исправления T025 и связанной документации, не всего проекта.

Прочитаны AGENTS.md, state/backlog, R004–R006, R019–R022, A001, A005,
A012, описание реализованных правил имён, ADR-001, карточки T002/T025
и исходное замечание F001 из [REVIEW-002](REVIEW-002.md).
Проверены также NameNormalizer, NameChangePlanner, NameLimits, NameIssue,
весь NameRulesTests, DocumentationTests, Compose и параметры сборки/тестов.

## Результат анализа

Новых подтверждённых дефектов в проверенных изменениях не выявлено.

F001 из REVIEW-002 устранён:

- `src/TypoErp.Domain/Catalog/Names/PortableNameRules.cs:46` теперь вызывает
  NameNormalizer.Normalize независимо от необязательного бизнес-лимита.
  Ошибка нормализации попадает в существующий catch и даёт InvalidUnicode.
- `src/TypoErp.Application/Catalog/Names/NameChangePlanner.cs:68` сохраняет
  непригодный вход и null-ключ; проверка целевого компонента возвращает ошибку,
  поэтому CanApply=false. Невычисленный ключ больше не даёт применимого элемента.
- `tests/TypoErp.Tests/NameRulesTests.cs:175` проверяет восемь сочетаний
  нормализации, очистки и бизнес-лимита для U+FFFE и U+D800: одиночный вход,
  дубликаты, смешанный пакет, сохранение остальных записей и отказ при
  непригодном занятом имени. Существующие тесты проверяют NFC/ordinal-коллизии,
  культуры, лимиты, переносимость и независимость настроек.

Изменение не вводит зависимости Domain от I/O/UI/EF Core и новых бизнес-правил.
Проверка бизнес-длины по-прежнему применяется к нормализованному имени.
Описание архитектуры соответствует коду; статусы T025/T002 Done и T003 Ready
согласованы с зависимостями и результатами проверок. История прежнего дефекта
сохранена. Требования и архитектурные решения менять не потребовалось.

## Выполненные проверки

- Read-only Git: `git status --short`, `git diff --stat`, `git diff`,
  `git diff --cached --stat`, `git log -3 --oneline` — установлены область
  проверки и отсутствие незавершённой InProgress-задачи.
- `docker compose run --rm --no-deps --entrypoint dotnet check test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-restore --settings tests.runsettings --filter FullyQualifiedName~NameRulesTests`
  — exit 0, текущие проекты собраны; 55 passed, 0 failed, 0 skipped.
  Первый sandbox-вызов получил exit 1 из-за доступа к Docker socket до запуска
  тестов; повторный вызов с разрешённым доступом завершился успешно.
- `docker compose run --rm --no-deps --entrypoint dotnet check csharpier check .`
  — exit 0, проверен 21 файл. Format не запускался: реализация не изменялась.
- Прочитан сохранённый TRX T025
  `.dev/results/_ed6e15a6637b_2026-10-20_14_34_24_net10.0.trx`:
  77 executed/passed, 0 failed, 0 notExecuted, включая восемь новых случаев.
  Это подтверждение прежнего запуска, не новый полный check этого review.
- После сохранения документации:
  `docker compose run --rm --no-deps --entrypoint dotnet check test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-build --no-restore --settings tests.runsettings --filter FullyQualifiedName~DocumentationTests`
  — exit 0, 2 passed, 0 failed, 0 skipped; проверены ссылки, ID, статусы
  карточек и зависимости backlog.
- `git diff --check` — exit 0. Контрольные суммы изменённых исходников и тестов
  совпали с началом review; diff остальных исходников и тестов пуст.

## Задачи и ограничения

Новых задач исправления нет: подтверждённых открытых замечаний не осталось.
[T025](../tasks/T025.md) и [T002](../tasks/T002.md) сохраняют Done;
следующая задача — T003 (Ready). Review не поручает её выполнение.

Полный тяжёлый check не повторялся: после записанного успешного check T025
реализация не менялась; текущий код собран и целевые тесты выполнены отдельно.
В этом review не запускались PostgreSQL/HTTP integration-тесты, E2E,
Windows/macOS, физические операции Storage и нагрузка. TRX не доказывает
сам по себе выполнение прежнего format; команда и результат сохранены в T025,
а текущее форматирование подтверждено отдельным CSharpier check.
Хранение данных, права, аренда и восстановление не входят в текущий diff;
проверка их будущей реализации остаётся в существующем backlog.
