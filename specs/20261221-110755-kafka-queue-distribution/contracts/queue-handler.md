# Публичный контракт Sitko.Core.Queue.Kafka

`QueueHandlerAttribute.DistributionStrategy` — именованное свойство типа `ConsumerDistributionStrategy` с публичным чтением и записью. Прежний конструктор остаётся доступен.

| Значение | KafkaFlow | Поведение |
|---|---|---|
| BytesSum = 0 (по умолчанию) | BytesSumDistributionStrategy | Существующее распределение по байтам ключа |
| PartitionKey = 1 | PartitionKeyDistributionStrategy | Назначение по номеру раздела независимо от ключа |
| FreeWorker = 2 | FreeWorkerDistributionStrategy | Свободный рабочий поток без гарантии порядка |

Общая стратегия обязательна для всех обычных обработчиков одной пары «топик, группа». Неизвестные значения и конфликт настроек приводят к InvalidOperationException при регистрации. Выбор стратегии не изменяет гарантии доставки.
