namespace Sitko.Core.Queue.Kafka;

public enum ConsumerDistributionStrategy
{
    BytesSum = 0,
    PartitionKey = 1,
    FreeWorker = 2
}
