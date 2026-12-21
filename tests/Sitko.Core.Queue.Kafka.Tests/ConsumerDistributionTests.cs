using System.Reflection;
using AwesomeAssertions;
using KafkaFlow.Producers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sitko.Core.App;
using Sitko.Core.Kafka;
using Xunit;

namespace Sitko.Core.Queue.Kafka.Tests;

public class ConsumerDistributionTests(ITestOutputHelper output)
    : BaseKafkaQueueTest<ConsumerDistributionTests.DistributionScope>(output)
{
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void LegacyConstructorDefaultsToBytesSum()
    {
        var constructor = typeof(QueueHandlerAttribute).GetConstructor(
            [typeof(string), typeof(int), typeof(int), typeof(ConsumerGroupRetryStrategy)]);
        constructor.Should().NotBeNull();
        constructor!.GetParameters().Select(parameter => parameter.Name)
            .Should().Equal("group", "parallelThreadCount", "bufferSize", "retryStrategy");
        constructor.GetParameters().Skip(1).Select(parameter => parameter.DefaultValue)
            .Should().Equal(20, 10, ConsumerGroupRetryStrategy.Simple);

        var legacy = new QueueHandlerAttribute("group");
        var explicitDefault = new QueueHandlerAttribute("group")
        {
            DistributionStrategy = ConsumerDistributionStrategy.BytesSum
        };
        legacy.DistributionStrategy.Should().Be(explicitDefault.DistributionStrategy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConflictingStrategiesAreRejected(bool reverse)
    {
        Type[] handlers = [typeof(DefaultHandler), typeof(PartitionHandler)];
        if (reverse)
        {
            Array.Reverse(handlers);
        }

        var exception = Assert.Throws<InvalidOperationException>(() => BuildRegistration(handlers));
        exception.Message.Should().Contain("RegistrationTopic").And.Contain("RegistrationGroup")
            .And.Contain("BytesSum").And.Contain("PartitionKey");
    }

    [Fact]
    public void UnknownStrategyIsRejected()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => BuildRegistration([typeof(UnknownHandler)]));
        exception.Message.Should().Contain("RegistrationTopic").And.Contain("RegistrationGroup").And.Contain("99");
    }

    [Fact]
    public void StrategiesAreIndependentAcrossPairs()
    {
        BuildRegistration([typeof(DefaultHandler), typeof(ExplicitDefaultHandler), typeof(OtherGroupHandler),
            typeof(OtherTopicHandler)]);
    }

    [Fact]
    public async Task PartitionKeyKeepsRecordsInOrder()
    {
        var scope = await GetScopeAsync();
        var progress = scope.GetService<ProcessingProgress>();
        try
        {
            await PublishAsync(scope, "PartitionDistribution", "a", new PartitionEvent("A"), 0);
            await WaitAsync(progress.FirstStarted.Task);
            await PublishAsync(scope, "PartitionDistribution", "b", new PartitionEvent("B"), 0);
            await PublishAsync(scope, "PartitionDistribution", "c", new PartitionEvent("C"), 1);

            var next = await WaitAsync(Task.WhenAny(progress.SecondStarted.Task, progress.OtherCompleted.Task));
            next.Should().BeSameAs(progress.OtherCompleted.Task);
            progress.SecondStarted.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            progress.ReleaseFirst.TrySetResult();
        }

        (await WaitAsync(progress.SecondStarted.Task)).Should().BeTrue();
    }

    [Fact]
    public async Task FreeWorkerProcessesSameKeyConcurrently()
    {
        var scope = await GetScopeAsync();
        var progress = scope.GetService<ProcessingProgress>();
        try
        {
            await PublishAsync(scope, "FreeDistribution", "a", new FreeEvent("A"), 0);
            await WaitAsync(progress.FirstStarted.Task);
            await PublishAsync(scope, "FreeDistribution", "a", new FreeEvent("B"), 0);

            (await WaitAsync(progress.SecondStarted.Task)).Should().BeFalse();
        }
        finally
        {
            progress.ReleaseFirst.TrySetResult();
        }
    }

    private static async Task PublishAsync(DistributionScope scope, string topic, string key, object message,
        int partition)
    {
        var options = scope.GetService<IOptions<KafkaQueueModuleOptions>>().Value;
        var producer = scope.GetService<IProducerAccessor>().GetProducer(options.ProducerName);
        var report = await WaitAsync(producer.ProduceAsync(options.GetPrefixedTopicName(topic), key, message,
            partition: partition));
        report.Partition.Value.Should().Be(partition);
    }

    private static Task<T> WaitAsync<T>(Task<T> task) =>
        task.WaitAsync(MessageTimeout, TestContext.Current.CancellationToken);

    private static void BuildRegistration(Type[] handlers)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddSitkoCore().AddModule<KafkaModule, KafkaModuleOptions>(options =>
            options.Brokers = ["localhost:9092"]);
        builder.AddKafkaQueue(options =>
            ScanTypes(options, [typeof(RegistrationEvent), typeof(OtherEvent), ..handlers]));
        using var host = builder.Build();
    }

    private static void ScanTypes(KafkaQueueModuleOptions options, Type[] types)
    {
        var assemblies = (HashSet<Assembly>)typeof(KafkaQueueModuleOptions)
            .GetProperty("Assemblies", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(options)!;
        assemblies.Add(new RegistrationAssembly(types));
    }

    // Each test scans only its selected handlers, including the private registration fixtures.
    private sealed class RegistrationAssembly(Type[] types) : Assembly
    {
        public override IEnumerable<Type> ExportedTypes => types;
    }

    [QueueEvent("RegistrationTopic", "distribution-registration")]
    private sealed class RegistrationEvent;

    [QueueEvent("OtherTopic", "distribution-other")]
    private sealed class OtherEvent;

    private abstract class RegistrationHandler<T> : BaseMessageHandler<T>
    {
        protected override Task Handle(T message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [QueueHandler("RegistrationGroup")]
    private sealed class DefaultHandler : RegistrationHandler<RegistrationEvent>;

    [QueueHandler("RegistrationGroup", DistributionStrategy = ConsumerDistributionStrategy.BytesSum)]
    private sealed class ExplicitDefaultHandler : RegistrationHandler<RegistrationEvent>;

    [QueueHandler("RegistrationGroup", DistributionStrategy = ConsumerDistributionStrategy.PartitionKey)]
    private sealed class PartitionHandler : RegistrationHandler<RegistrationEvent>;

    [QueueHandler("RegistrationGroup", DistributionStrategy = (ConsumerDistributionStrategy)99)]
    private sealed class UnknownHandler : RegistrationHandler<RegistrationEvent>;

    [QueueHandler("OtherGroup", DistributionStrategy = ConsumerDistributionStrategy.PartitionKey)]
    private sealed class OtherGroupHandler : RegistrationHandler<RegistrationEvent>;

    [QueueHandler("RegistrationGroup", DistributionStrategy = ConsumerDistributionStrategy.FreeWorker)]
    private sealed class OtherTopicHandler : RegistrationHandler<OtherEvent>;

    public sealed class DistributionScope : BaseKafkaQueueTestScope
    {
        protected override IHostApplicationBuilder ConfigureServices(IHostApplicationBuilder builder, string name)
        {
            builder.Services.AddSingleton<ProcessingProgress>();
            return base.ConfigureServices(builder, name);
        }

        protected override void ConfigureQueue(KafkaQueueModuleOptions options)
        {
            options.TopicPrefix = Id.ToString();
            options.GroupPrefix = Id.ToString();
            ScanTypes(options, [typeof(PartitionEvent), typeof(PartitionEventHandler),
                typeof(FreeEvent), typeof(FreeEventHandler)]);
        }
    }

    private sealed class ProcessingProgress
    {
        private readonly TaskCompletionSource firstCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OtherCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task HandleAsync(string name, CancellationToken cancellationToken)
        {
            switch (name)
            {
                case "A":
                    FirstStarted.TrySetResult(true);
                    await ReleaseFirst.Task.WaitAsync(cancellationToken);
                    firstCompleted.TrySetResult();
                    break;
                case "B":
                    SecondStarted.TrySetResult(firstCompleted.Task.IsCompleted);
                    break;
                case "C":
                    OtherCompleted.TrySetResult();
                    break;
            }
        }
    }

    [QueueEvent("PartitionDistribution", "distribution-partition")]
    private sealed record PartitionEvent(string Name);

    [QueueHandler("PartitionDistribution", parallelThreadCount: 2, retryStrategy: ConsumerGroupRetryStrategy.None,
        DistributionStrategy = ConsumerDistributionStrategy.PartitionKey)]
    private sealed class PartitionEventHandler(ProcessingProgress progress) : BaseMessageHandler<PartitionEvent>
    {
        protected override Task Handle(PartitionEvent message, CancellationToken cancellationToken) =>
            progress.HandleAsync(message.Name, cancellationToken);
    }

    [QueueEvent("FreeDistribution", "distribution-free")]
    private sealed record FreeEvent(string Name);

    [QueueHandler("FreeDistribution", parallelThreadCount: 2, retryStrategy: ConsumerGroupRetryStrategy.None,
        DistributionStrategy = ConsumerDistributionStrategy.FreeWorker)]
    private sealed class FreeEventHandler(ProcessingProgress progress) : BaseMessageHandler<FreeEvent>
    {
        protected override Task Handle(FreeEvent message, CancellationToken cancellationToken) =>
            progress.HandleAsync(message.Name, cancellationToken);
    }
}
