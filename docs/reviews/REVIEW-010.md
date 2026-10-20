# REVIEW-010. Самостоятельное review исправления F003 (T027)

## Область проверки

Изменения ProductRules и ProductRulesTests, повторная оценка критериев
T003/T026/T004 и готовности T005. Дата: 2026-10-20.

## Изученные требования и код

- R004/R005/R006/R008/R009/R010/R021; архитектурные ограничения Domain и Storage.
- ProductRules, ProductValidation, NameNormalizer, PortableNameRules;
  тесты классификации/коллизий и критерии карточек T003/T026/T004.
- Исходный F003 из REVIEW-009 и текущий git diff.

## Результат

F003 исправлен. Исходное имя без последнего расширения разбирается до первого
`_` или char.IsWhiteSpace, затем префикс нормализуется. Это сохраняет начальный
разделитель и поддержку внутренних Unicode-пробелов, NFC и ordinal-сравнения.
Полный нормализованный ключ по-прежнему используется для коллизий, служебных
исключений и расширения; ошибка Unicode обрабатывается до извлечения префикса.

` card.pdf` и `  card_01.pdf` получают пустой префикс, CategoryKey=null,
CategoryAmbiguous и IsValid=false. Файлы ` cover.jpg` / ` video.mp4` рядом с
card.pdf становятся сборкой с пустым префиксом, вызывают конфликт категории
и не дают признаков обложек. Проверены также NBSP и EM SPACE.
Невалидный результат сохраняет файлы для диагностики. Существующие правила
последнего расширения, служебных файлов, настраиваемых расширений, отсутствия
обложек, ошибок имён, смешанных категорий и NFC-коллизий проходят тесты.

Подтверждённых новых замечаний нет. Критерий классификации T003 восстановлен,
остальные критерии покрываются прежними и новыми тестами. Код Storage не менялся;
его контрактные регрессии F002, сбои, конкуренция и лимиты проходят. Критерии
T026/T004 остаются выполненными. T003/T026/T004 повторно Done, T005 Ready.
Новых задач исправления нет; требования и ADR не менялись.

## Выполненные проверки

Полные команды записаны в [T027](../tasks/T027.md).

- До исправления — 10 failed / 0 passed / 0 skipped, exit 1:
  `.dev/results/t027-before.trx`. Ошибки подтверждают F003.
- После исправления — 172 passed / 0 failed / 0 skipped, exit 0:
  `.dev/results/t027-after.trx` (правила товара, имён и Storage).
- Tool restore и CSharpier format — exit 0, 29 файлов.
- Итоговый `docker compose run --rm check` — exit 0: locked restore,
  Release build с 0 warnings / 0 errors, CSharpier check — 29 файлов,
  194 passed / 0 failed / 0 skipped, включая тестовую PostgreSQL.
  TRX: `.dev/results/_9600b0e6bdc4_2026-10-20_15_23_58_net10.0.trx`.

- После актуализации документов: `docker compose run --rm --no-deps web dotnet test tests/TypoErp.Tests/TypoErp.Tests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~DocumentationTests' --logger 'trx;LogFileName=t027-docs.trx' --results-directory /workspace/.dev/results`
  — exit 0, 2 passed / 0 failed / 0 skipped; TRX `.dev/results/t027-docs.trx`.
- Счётчики четырёх TRX сверены через ElementTree; граф из 27 задач без циклов
  (Python-проверка), state — 57 строк. `git diff --check` — exit 0.

## Ограничения

Проверена чистая логика Domain и существующие регрессии, без физических товаров,
рабочей БД, браузерного E2E и LocalStorage на Windows/Linux. Постоянное хранение,
CRUD и исправление товаров пользователем ещё не реализованы; остаются в backlog.
Это review одной задачи, покрытие всего проекта сохранено отдельно в REVIEW-009.
