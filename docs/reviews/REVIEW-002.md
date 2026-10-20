# REVIEW-002. Review текущих изменений T002

Дата: 2026-10-20. Review завершено; исправления кода не выполнялись.

## Область проверки

Незакоммиченные изменения относительно HEAD `3e8bf9f`, включая untracked-файлы:
пять новых C#-файлов Domain/Application, NameRulesTests, ADR-001, карточка T002,
изменения architecture, backlog и state. Staged-изменений на начало review нет.
Исходные пользовательские изменения сохранены.

Изучены AGENTS.md, R004–R006, связанные R019–R022, A001, A003, A005, A012,
раздел архитектуры после T002 и ADR-001. Проверены нормализация и культуры,
переносимость, символьные/байтовые границы, область уникальности, настройки,
обработка ошибок Unicode, тесты и согласованность документации.
Для оценки проверок дополнительно прочитаны Compose, csproj, общие параметры
сборки, DocumentationTests и защита тестового подключения PostgreSQL.

## Подтверждённое замечание

### F001 — P2. Ошибка нормализации может дать применимый план без ключа идентичности

Файлы и строки:
- `src/TypoErp.Application/Catalog/Names/NameChangePlanner.cs:68–79` — результат
  TryNormalize передаётся в NameChange без самостоятельной диагностики ошибки;
- тот же файл, `:38–40` — записи с null-ключом исключаются из поиска коллизий;
- `src/TypoErp.Domain/Catalog/Names/PortableNameRules.cs:42–58` — нормализация
  вызывается лишь при заданном BusinessMaxCharacters; строгий UTF-8 не выявляет
  все случаи, которые отклоняет нормализация .NET.

Минимальное воспроизведение в текущем Linux SDK-контейнере:

```csharp
var plan = NameChangePlanner.Plan(
    ["\uFFFE", "\uFFFE"],
    [],
    new() { NormalizePhysicalNames = true }
);
// Обе записи: NormalizedKey == null, Issues.Count == 0, CanApply == true.
```

`NameNormalizer.Normalize("\uFFFE")` выбрасывает ArgumentException,
но `PortableNameRules.ValidateComponent("\uFFFE", new())` возвращает пустой
список. TryNormalize подавляет исключение и возвращает null; CanApply зависит
только от Issues. Ошибка повторяется с выключенной нормализацией физических имён.
При BusinessMaxCharacters=200 появляется InvalidUnicode и CanApply=false:
безопасность проверки ошибочно зависит от необязательного бизнес-лимита.

Ожидается: если ключ идентичности построить нельзя, каждый такой элемент получает
понятную русскую диагностику и CanApply=false независимо от бизнес-лимита и
настроек преобразования. Не требуется придумывать ключ для непригодного имени.

Последствие: планировщик разрешает применение имён без проверенной идентичности,
включая повторяющиеся входы; обещание безопасной проверки коллизий R004 и критерий
T002 не выполнены. Реальной перезаписи файлов не наблюдалось: физического адаптера
и вызовов плана из операций пока нет. Это дефект API, который нужно устранить до
его дальнейшего использования. Существующий тест MalformedUnicodeProducesDiagnostics
проверяет одиночный суррогат U+D800, который отклоняет и UTF-8, поэтому пробел
в диагностике им не выявляется.

Задача исправления: [T025](../tasks/T025.md), Ready. Других подтверждённых дефектов
в проверенном diff не выявлено.

## Выполненные проверки

- Read-only `git status --short`, `git diff --stat`, `git diff`,
  `git diff --cached --stat`, `git log -5 --oneline`: область review установлена.
- `docker compose run --rm --no-deps --entrypoint dotnet check test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-build --no-restore --settings tests.runsettings --filter FullyQualifiedName~NameRulesTests`
  — exit 0, 47 passed, 0 failed, 0 skipped. Использован существующий Release build.
  Первый вызов без доступа к Docker socket завершился exit 1 до запуска тестов;
  проверка выполнена повторно с разрешённым доступом.
- Временный console-проект `/tmp/typoerp-review-002/Probe.csproj` компилирует
  непосредственно текущие пять C#-файлов через Compile Include, без изменения
  solution и тестов. Команда:
  `docker compose run --rm --no-deps -v /tmp/typoerp-review-002:/review --entrypoint dotnet check run --project /review/Probe.csproj`
  — два завершённых запуска, оба exit 1: 41 дополнительная проверка, 40 успешны,
  1 выявила F001 (null-ключ при CanApply=true). Проверены Unicode noncharacters,
  дополнительные плоскости/регистры, NFC, пробельные символы, зарезервированные
  имена, комбинации настроек и коллизии с занятыми именами. Во втором запуске
  отдельно выведена матрица двух одинаковых U+FFFE при NormalizePhysicalNames
  false/true и BusinessMaxCharacters null/200; результаты приведены выше.
  Это диагностический эксперимент, не новый тест проекта.
- `docker compose run --rm --no-deps --entrypoint dotnet check csharpier check .`
  — exit 0, проверен 21 файл. Format не запускался: код не изменялся.
- Прочитан сохранённый TRX T002
  `.dev/results/_ad69caf11e93_2026-10-20_14_24_23_net10.0.trx`:
  69 executed/passed, 0 failed, 0 notExecuted, включая 47 NameRulesTests.
  Это подтверждение прежнего запуска, а не новый полный check в данном review.

- После обновления отчёта, карточек и статусов:
  `docker compose run --rm --no-deps --entrypoint dotnet check test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-build --no-restore --settings tests.runsettings --filter FullyQualifiedName~DocumentationTests`
  — exit 0, 2 passed, 0 failed, 0 skipped. Проверены ссылки, ID, статусы
  и зависимости backlog/карточек.
- `git diff --check` — exit 0 после сохранения документов.
  `docs/state.md` — 55 строк. Исходники и тесты проекта не изменялись.
- Дополнительный обход графа зависимостей backlog через Python — exit 0:
  25 задач, циклов нет.

## Ограничения и результат

Полный тяжёлый check не повторялся: реализация после успешного check T002 не
менялась; целевые тесты и компиляция текущих правил выполнены отдельно.
В этом review не запускались integration-тесты PostgreSQL и HTTP, браузерные
E2E, физические rename, Windows/macOS I/O и нагрузочные проверки.
Хранение, права, аренда, восстановление и ZIP не входят в текущие изменения;
их отсутствие не считается дефектом T002. Сохранность данных при реальном
переименовании этим review не подтверждается.

Требования не менялись. T002 повторно открыта как Blocked до выполнения T025;
T003 возвращена в Planned по зависимости. Следующая Ready-задача — T025.
Review не является поручением выполнять исправление.
