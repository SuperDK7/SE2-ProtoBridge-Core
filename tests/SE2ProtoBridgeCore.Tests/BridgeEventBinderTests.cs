namespace SE2ProtoBridgeCore.Tests;

using System;
using SE2ProtoBridgeCore;

public sealed class BridgeEventBinderTests
{
    private delegate void CustomZero();

    private delegate void CustomTwo(string a, int b);

    private delegate int NonVoid();

    private delegate void ByRefHandler(ref int x);

#pragma warning disable CS0067 // events are bound via reflection
    private sealed class Source
    {
        public event Action? Plain;

        public event Action<string>? OneArg;

        public event Action<string, int>? TwoArgs;

        public event CustomZero? CustomNoArgs;

        public event CustomTwo? CustomTwoArgs;

        public event EventHandler<EventArgs>? Standard;

        public event NonVoid? Returns;

        public event ByRefHandler? ByRef;

        public event Action<int, int, int>? ThreeArgs;

        public void RaisePlain() => Plain?.Invoke();

        public void RaiseOne() => OneArg?.Invoke("x");

        public void RaiseTwo() => TwoArgs?.Invoke("x", 1);

        public void RaiseCustomZero() => CustomNoArgs?.Invoke();

        public void RaiseCustomTwo() => CustomTwoArgs?.Invoke("x", 2);

        public void RaiseStandard() => Standard?.Invoke(this, EventArgs.Empty);

        public bool HasPlain => Plain is not null;

        public bool HasOne => OneArg is not null;
    }
#pragma warning restore CS0067

    [Theory]
    [InlineData(nameof(Source.Plain))]
    [InlineData(nameof(Source.OneArg))]
    [InlineData(nameof(Source.TwoArgs))]
    [InlineData(nameof(Source.CustomNoArgs))]
    [InlineData(nameof(Source.CustomTwoArgs))]
    [InlineData(nameof(Source.Standard))]
    public void BindsEveryCompatibleSignature_AndUnsubscribes(string eventName)
    {
        var source = new Source();
        var hits = 0;
        var sub = BridgeEventBinder.TryBind(source, eventName, () => hits++);
        Assert.NotNull(sub);

        Raise(source, eventName);
        Assert.Equal(1, hits);

        sub!.Dispose();
        Raise(source, eventName);
        Assert.Equal(1, hits);

        sub.Dispose(); // idempotent
    }

    private static void Raise(Source s, string name)
    {
        switch (name)
        {
            case nameof(Source.Plain): s.RaisePlain(); break;
            case nameof(Source.OneArg): s.RaiseOne(); break;
            case nameof(Source.TwoArgs): s.RaiseTwo(); break;
            case nameof(Source.CustomNoArgs): s.RaiseCustomZero(); break;
            case nameof(Source.CustomTwoArgs): s.RaiseCustomTwo(); break;
            case nameof(Source.Standard): s.RaiseStandard(); break;
            default: throw new ArgumentOutOfRangeException(nameof(name));
        }
    }

    [Theory]
    [InlineData(nameof(Source.Returns))]
    [InlineData(nameof(Source.ByRef))]
    [InlineData(nameof(Source.ThreeArgs))]
    [InlineData("DoesNotExist")]
    public void ReturnsNull_ForUnsupportedOrMissingEvents(string eventName)
    {
        var source = new Source();
        Assert.Null(BridgeEventBinder.TryBind(source, eventName, () => { }));
        Assert.False(source.HasPlain);
    }

    [Fact]
    public void Unsubscribe_TargetsTheSameInstanceItWasBoundTo()
    {
        var first = new Source();
        var second = new Source();
        var hits = 0;

        var sub = BridgeEventBinder.TryBind(first, nameof(Source.Plain), () => hits++)!;
        // A different instance with the same handler must be unaffected by disposing the first subscription.
        var other = BridgeEventBinder.TryBind(second, nameof(Source.Plain), () => hits += 10)!;

        sub.Dispose();
        first.RaisePlain();
        second.RaisePlain();
        Assert.Equal(10, hits);
        other.Dispose();
    }

    [Fact]
    public void MultipleBindingsOfTheSameHandlerAreIndependent()
    {
        var source = new Source();
        var hits = 0;
        void Handler() => hits++;
        var a = BridgeEventBinder.TryBind(source, nameof(Source.OneArg), Handler)!;
        var b = BridgeEventBinder.TryBind(source, nameof(Source.OneArg), Handler)!;

        source.RaiseOne();
        Assert.Equal(2, hits);

        a.Dispose();
        source.RaiseOne();
        Assert.Equal(3, hits);

        b.Dispose();
        source.RaiseOne();
        Assert.Equal(3, hits);
        Assert.False(source.HasOne);
    }

    [Fact]
    public void Combine_DisposesAllPartsEvenIfOneThrows()
    {
        var disposed = 0;
        var parts = new IDisposable[]
        {
            new BridgeSubscription(() => throw new InvalidOperationException("x")),
            new BridgeSubscription(() => disposed++),
        };
        var combined = BridgeSubscription.Combine(parts);
        Assert.Null(Record.Exception(combined.Dispose));
        Assert.Equal(1, disposed);
    }

#pragma warning disable CS0067 // events are bound via reflection
    private abstract class BaseEventSource
    {
        private event Action<string>? SecretEvent;

        protected event Action? ProtectedBaseEvent;

        public void RaiseSecret(string value) => SecretEvent?.Invoke(value);

        public void RaiseProtected() => ProtectedBaseEvent?.Invoke();

        public bool HasSecret => SecretEvent is not null;

        public bool HasProtected => ProtectedBaseEvent is not null;
    }

    private sealed class DerivedEventSource : BaseEventSource
    {
        private event Action? PrivateLeafEvent;

        public void RaisePrivateLeaf() => PrivateLeafEvent?.Invoke();

        public bool HasPrivateLeaf => PrivateLeafEvent is not null;
    }
#pragma warning restore CS0067

    [Fact]
    public void BindsPrivateAndProtectedEventsDeclaredOnAbstractBaseClass()
    {
        var derived = new DerivedEventSource();
        var secretHits = 0;
        var protectedHits = 0;
        var leafHits = 0;

        var secretSub = BridgeEventBinder.TryBind(derived, "SecretEvent", () => secretHits++);
        var protectedSub = BridgeEventBinder.TryBind(derived, "ProtectedBaseEvent", () => protectedHits++);
        var leafSub = BridgeEventBinder.TryBind(derived, "PrivateLeafEvent", () => leafHits++);

        Assert.NotNull(secretSub);
        Assert.NotNull(protectedSub);
        Assert.NotNull(leafSub);

        derived.RaiseSecret("alpha");
        derived.RaiseProtected();
        derived.RaisePrivateLeaf();

        Assert.Equal(1, secretHits);
        Assert.Equal(1, protectedHits);
        Assert.Equal(1, leafHits);

        secretSub!.Dispose();
        protectedSub!.Dispose();
        leafSub!.Dispose();

        derived.RaiseSecret("beta");
        derived.RaiseProtected();
        derived.RaisePrivateLeaf();

        Assert.Equal(1, secretHits);
        Assert.Equal(1, protectedHits);
        Assert.Equal(1, leafHits);
        Assert.False(derived.HasSecret);
        Assert.False(derived.HasProtected);
        Assert.False(derived.HasPrivateLeaf);
    }
}
