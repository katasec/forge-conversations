using System.Reflection;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using Microsoft.Extensions.Logging;
using Orleans;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 54 F1/F2 failure boundaries of the per-Host hub, as unit tests over a scripted grain: a
/// failed renewal is logged and still sends the catch-up; a failed unsubscribe never fails the
/// reader's teardown; a failed first attach leaves no link behind.
/// </summary>
public class ConversationEventHubTests
{
    private static readonly ConversationAddress Address = new("dev", Guid.NewGuid());

    [Fact]
    public async Task RenewalSubscribeFailure_IsLogged_AndReadersStillCatchUp()
    {
        var grains = new ScriptedGrains();
        var logger = new ListLogger();
        var hub = new ConversationEventHub(grains.Factory, logger);
        await using var subscription = await hub.SubscribeAsync(Address, CancellationToken.None);

        grains.FailSubscribe = true;
        await hub.RenewAllAsync(CancellationToken.None);

        Assert.True(subscription.Reader.TryRead(out var item));
        Assert.True(item.IsCatchUp);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(Address.PartitionKey, warning.Message);
    }

    [Fact]
    public async Task LastReaderUnsubscribeFailure_DoesNotThrow_DeletesTheReference_AndTheNextReaderReattaches()
    {
        var grains = new ScriptedGrains();
        var hub = new ConversationEventHub(grains.Factory, new ListLogger());
        var first = await hub.SubscribeAsync(Address, CancellationToken.None);
        var second = await hub.SubscribeAsync(Address, CancellationToken.None);
        Assert.Equal(1, grains.Subscribes); // One observer per Host per conversation.

        grains.FailUnsubscribe = true;
        await first.DisposeAsync();
        Assert.Equal(0, grains.Deletes);
        await second.DisposeAsync();

        Assert.Equal(1, grains.Deletes);
        await using var third = await hub.SubscribeAsync(Address, CancellationToken.None);
        Assert.Equal(2, grains.Subscribes);
    }

    [Fact]
    public async Task FirstAttachFailure_Throws_AndTheNextReaderStartsClean()
    {
        var grains = new ScriptedGrains { FailSubscribe = true };
        var hub = new ConversationEventHub(grains.Factory, new ListLogger());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await hub.SubscribeAsync(Address, CancellationToken.None));
        Assert.Equal(1, grains.Deletes);

        grains.FailSubscribe = false;
        await using var subscription = await hub.SubscribeAsync(Address, CancellationToken.None);
        Assert.Equal(1, grains.Subscribes); // Counts successful subscribes: the fresh link attached.
    }

    /// <summary>A grain factory whose one conversation grain answers only subscribe/unsubscribe,
    /// each of which can be made to fail; every other member is unsupported.</summary>
    internal sealed class ScriptedGrains
    {
        public ScriptedGrains()
        {
            var grain = DispatchProxy.Create<IConversationGrain, GrainProxy>();
            ((GrainProxy)(object)grain).Owner = this;
            var factory = DispatchProxy.Create<IGrainFactory, FactoryProxy>();
            ((FactoryProxy)(object)factory).Owner = this;
            ((FactoryProxy)(object)factory).Grain = grain;
            Factory = factory;
        }

        public IGrainFactory Factory { get; }
        public bool FailSubscribe { get; set; }
        public bool FailUnsubscribe { get; set; }
        public int Subscribes { get; set; }
        public int Deletes { get; set; }
    }

    public class GrainProxy : DispatchProxy
    {
        internal ScriptedGrains Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            nameof(IConversationGrain.SubscribeAsync) => Owner.FailSubscribe
                ? Task.FromException(new InvalidOperationException("subscribe failed"))
                : Subscribed(),
            nameof(IConversationGrain.UnsubscribeAsync) => Owner.FailUnsubscribe
                ? Task.FromException(new InvalidOperationException("unsubscribe failed"))
                : Task.CompletedTask,
            _ => throw new NotSupportedException(targetMethod.Name),
        };

        private Task Subscribed()
        {
            Owner.Subscribes++;
            return Task.CompletedTask;
        }
    }

    public class FactoryProxy : DispatchProxy
    {
        internal ScriptedGrains Owner { get; set; } = null!;
        internal IConversationGrain Grain { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IGrainFactory.GetGrain) when targetMethod.IsGenericMethod:
                    return Grain;
                case nameof(IGrainFactory.CreateObjectReference):
                    return args![0];
                case nameof(IGrainFactory.DeleteObjectReference):
                    Owner.Deletes++;
                    return null;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    private sealed class ListLogger : ILogger<ConversationEventHub>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
