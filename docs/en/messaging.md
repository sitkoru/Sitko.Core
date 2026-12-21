# Queues and background tasks

[Русский](../ru/messaging.md) · [All topics](README.md)

## IQueue: in-process

`Sitko.Core.Queue` defines `IQueue`, processors and middleware.
After [registering Sitko.Core](application.md), register the queue with
`AddInMemoryQueue(...)` from `Sitko.Core.Queue.InMemory`.

For an in-process queue without an external server:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sitko.Core.App;
using Sitko.Core.Queue;
using Sitko.Core.Queue.InMemory;

var builder = Host.CreateApplicationBuilder(args);
builder.AddSitkoCore().AddInMemoryQueue();
using var host = builder.Build();
await host.StartAsync();
var queue = host.Services.GetRequiredService<IQueue>();
var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var subscription = await queue.SubscribeAsync<Notice>((message, context) =>
{
    Console.WriteLine(message.Text);
    received.TrySetResult();
    return Task.FromResult(true);
});
await queue.PublishAsync(new Notice("Hello"));
await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
await host.StopAsync();

public record Notice(string Text);
```

Expected output: `Hello`. The example explicitly waits up to five seconds for reception:
publishing and callback completion are separate events. Keep the application Host
alive until the required work finishes. InMemory does not persist messages across
restarts or connect separate processes.

The section is `Queue:InMemory`. Options expose
`RegisterProcessor<TProcessor,TMessage>()`, `RegisterProcessors<TAssembly>()`,
`RegisterMiddleware<T>()` and `ConfigureMessage<T>(...)`. Processors have scoped
lifetimes. Request/reply (`RequestAsync`/`ReplyAsync`) and explicit unsubscribe
(`UnsubscribeAsync`) are available. Check publication/subscription results and
missing replies; transport acceptance does not prove business operation completion.

## Kafka

`Sitko.Core.Kafka` provides KafkaFlow infrastructure under section `Kafka`.
The package uses `Confluent.Kafka` 2.16.0 with `librdkafka` 2.16.0. This client allows a static consumer to rejoin the group after its session times out while waiting for a Heartbeat response.
Set `Brokers`, security parameters and suitable topic settings.
`TopicPartitionsCount=24`, `TopicReplicationFactor=1`, `AutoOffsetReset=Latest`;
these defaults are not a production cluster reliability policy.

`Sitko.Core.Queue.Kafka` uses `AddKafkaQueue(options => options.AddAssembly<TAssembly>())`.
It adds the common Kafka module if not already registered. Its API is separate:
`IEventProducer.Produce(key, message)`, `QueueEventAttribute`, `QueueHandlerAttribute`
and `QueueBatchHandlerAttribute`; it is not an `IQueue` transport.
Section `Kafka:Queue` contains `TopicPrefix`, `GroupPrefix`, `StartConsumers=true`
and `SimpleRetryCount=5`. Current name construction inserts a hyphen between
prefix and name even when the prefix is empty; align actual names with other parties.

For consumer handlers, only `Simple` connects retry handling; `Forever`, `DurableOrdered`
and `DurableLatest` do not implement those policies. The API does not guarantee
exactly-once execution or automatically protect application side effects.
See [Kafka tests](../../tests/Sitko.Core.Queue.Kafka.Tests) for registrations and handlers.

Set `QueueHandlerAttribute.DistributionStrategy` on a regular handler to choose how its
consumer assigns records to workers.

- `BytesSum` (default) assigns records by the sum of the key bytes.
- `PartitionKey` processes records from each partition in order, even when keys differ.
  The worker index is `partition number % worker count`. With four workers,
  partitions 0 and 4 share a worker, so a slow record from partition 0 can delay a
  record from partition 4. Partitions on different workers can make progress independently.
- `FreeWorker` assigns records to available workers without preserving partition order.

All regular handlers for the same topic and consumer group must use the same strategy.
Registration rejects conflicting or unknown values. Batch handlers use their own configuration.

### Delivery confirmation

Use `await producer.ProduceAsync(key, message)` when the application needs a
delivery result. It returns `Confluent.Kafka.DeliveryResult<byte[], byte[]>`
with `Persisted` status, a nonempty `Topic`, and nonnegative `Partition` and
`Offset`. This confirms a broker write, not consumer handler completion.

```csharp
var report = await producer.ProduceAsync(key, message);
Console.WriteLine($"{report.Topic}/{report.Partition.Value}/{report.Offset.Value}");
```

`Produce(key, message)` sends without returning a delivery report to the caller.
Both methods use the same registration, routing and event serialization.
Custom `IEventProducer` implementations must implement `ProduceAsync`.

`ProduceAsync` preserves the original KafkaFlow exceptions. For
`ProduceException<byte[], byte[]>`, inspect `DeliveryResult.Status`:
`PossiblyPersisted` means the write may have happened. `NotPersisted` alone does not
prove non-delivery: Confluent.Kafka 2.16.0 recreates some error reports in
`ProduceAsync`, losing their original persistence status. Even a timeout with
`NotPersisted` is therefore unsafe to retry. Other exceptions without
a reliable report do not prove non-delivery: an exception can occur after the write.
A missing report, unconfirmed status or invalid coordinates causes
`InvalidOperationException`; this also does not prove non-delivery.

The method adds no application retries unless explicitly configured. Kafka's internal retries remain in effect;
defaults are `MessageTimeout=12s`, `EnableIdempotence=true`, `Acks=All`.
Calling the method again is a new send and may create a duplicate when the previous
outcome is unknown. Producer idempotence does not remove that risk.

There is no `CancellationToken` parameter. Stopping the wait with `WaitAsync`
does not stop the original send; retain the original task to observe its eventual
outcome. Cancellation or a wait timeout does not imply that no write occurred.
`MessageTimeout` bounds Kafka delivery, not all custom middleware and completion
handlers. The method does not persist unsent messages across process restarts.

### Additional safe retries

An application can retry when the producer's local queue is full and has not
accepted the message. Register a common policy or one for a specific event type
before building the Host:

```csharp
using Sitko.Core.Queue.Kafka;
using Polly;

builder.Services.AddKafkaProducerResiliencePipeline(options =>
{
    options.MaxRetryAttempts = 2;
    options.Delay = TimeSpan.FromMilliseconds(100);
    options.BackoffType = DelayBackoffType.Exponential;
});

// Example: Notice is an event type registered by the application.
builder.Services.AddKafkaProducerResiliencePipeline<Notice>(options =>
{
    options.MaxRetryAttempts = 4;
    options.Delay = TimeSpan.FromMilliseconds(200);
});

// Example: CriticalNotice is another registered event type.
builder.Services.DisableKafkaProducerResiliencePipeline<CriticalNotice>();
```

An event policy or explicit disable takes precedence over the common policy;
policies do not stack. Selection uses `T` in `ProduceAsync<T>`, just like routing,
not the runtime type of the object. The last registration for the same scope wins.
Without an applicable policy there is one send. `Produce` and `Tasks.Kafka`
do not use these settings.

Configuration uses standard `Polly.Retry.RetryStrategyOptions`. Internally,
named pipelines are registered through `Microsoft.Extensions.Resilience`;
the library chooses the names. Arbitrary pipelines, timeouts and hedging cannot
be attached. `MaxRetryAttempts` counts additional attempts, so `2` permits up to
three sends. Standard delays, jitter, `DelayGenerator`, `OnRetry` and an additional
`ShouldHandle` predicate can be configured.

The mandatory guard permits only nonfatal `Local_QueueFull` in a
`ProduceException<byte[], byte[]>` with `NotPersisted`, the same topic,
`Offset.Unset`, and partition `Any` or a nonnegative partition. The application's
`ShouldHandle` can narrow this set, never broaden it. Success, missing or invalid
reports, unknown outcomes, timeouts, serialization, authorization, size and
configuration errors do not permit a retry. Exhaustion preserves the last original
exception and its `DeliveryResult`.

Attempts are sequential and retain the key, event object and route. Budget for
Kafka's internal waits plus the additional delays: a new attempt receives a fresh
Kafka delivery budget. Ordering between concurrent calls, exactly-once processing
and survival across process failure are not guaranteed.

Sources: [Confluent 2.16.0 report recreation](https://github.com/confluentinc/confluent-kafka-dotnet/blob/v2.16.0/src/Confluent.Kafka/Producer.cs#L911-L919)
and [local queue rejection before accepting a message](https://github.com/confluentinc/librdkafka/blob/v2.16.0/src/rdkafka_int.h#L905-L924).
Implementation: [policy registration](../../src/Sitko.Core.Queue.Kafka/KafkaProducerResilienceExtensions.cs).

## Stateful tasks

`Sitko.Core.Tasks` defines task state models, executors and maintenance;
`Sitko.Core.Tasks.Kafka` dispatches through Kafka and persists tasks through EF.
`AddKafkaTasks<TBaseTask,TDbContext>(...)` needs application models and a subclass of
`TasksDbContext<TBaseTask>`. Configure `TasksTopic`,
`AddExecutorsFromAssemblyOf<TAssembly>()`, then `AddTask<...>(cronExpression)`
for schedules. `configurePostgres=false` by default: register the context yourself
or explicitly enable PostgreSQL configuration. `configureKafka=true` adds the
common module only if absent.

The section is `Kafka:Tasks:<base task type name>`. Shared settings include
`IsAllTasksDisabled`, `DisabledTasks`, `AllTasksRetentionDays`, `RetentionDays`,
`TasksInactivityTimeout` (30 minutes), `TasksWaitTimeout` (60 minutes),
`StuckTasksProcessMode=Fail`, `UseDistributedLock=true`, `RetryDelayInSeconds=60`.
Default topic/group prefixes include the application and environment.

Each task executor receives its own DI scope, disposed after execution and result
persistence finish. Kafka partition rebalancing and disposal of the message scope
do not cancel a task that has already started.

During graceful shutdown, the application stops accepting new executions and
signals cancellation to active executors. Executors must forward that token to
asynchronous operations. The standard `BaseTaskExecutor` persists expected
cancellation as `Fails`, without an automatic retry. Final state persistence uses a
separate token, so cancelling the work does not prevent finalization. The application waits for active executions
within the host shutdown budget. A task that ignores cancellation may outlive that
budget; persistence after the deadline or forced process termination is not guaranteed.

Verify delivery, successful/failed completion, retry and persisted state in an
isolated environment. For a real Kafka/PostgreSQL example, see
[Tasks.Kafka.Tests](../../tests/Sitko.Core.Tasks.Kafka.Tests).
Sources: [IQueue](../../src/Sitko.Core.Queue/IQueue.cs),
[Kafka](../../src/Sitko.Core.Queue.Kafka/KafkaQueueModule.cs),
[tasks](../../src/Sitko.Core.Tasks.Kafka/ApplicationExtensions.cs).
