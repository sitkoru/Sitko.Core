# Проверка общей конфигурации PostgreSQL

16 декабря 2026 года. [Исправление](fix.md) проверено.

- До правки новый тест получил два вызова функции настройки вместо одного.
  После правки он подтвердил один вызов, общий экземпляр настроек EF и базу
  `pool_test` у контекстов из DI и фабрики.
- Для тестов транзакций требуется PostgreSQL. Первый прогон без переключения
  с InMemory не прошёл. С локальным PostgreSQL 17.9 и `Tests__UsePostgres=true`
  команда `dotnet test --project tests/Sitko.Core.Repository.EntityFrameworkCore.Tests/Sitko.Core.Repository.EntityFrameworkCore.Tests.csproj --no-restore`
  прошла полностью, 71 из 71.

Проверка не измеряет количество физических соединений и расход памяти.
