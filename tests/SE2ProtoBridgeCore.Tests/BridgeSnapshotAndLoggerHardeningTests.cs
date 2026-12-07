namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

public sealed class BridgeSnapshotStoreHardeningTests
{
    private sealed class Holder
    {
        public string? Name { get; set; }

        public int Number { get; set; } = 1;
    }

    private sealed class Fragile
    {
        private int _value = 1;

        public bool FailOnSet { get; set; }

        public int Value
        {
            get => _value;
            set
            {
                if (FailOnSet)
                {
                    throw new InvalidOperationException("restore refused");
                }

                _value = value;
            }
        }
    }

    [Fact]
    public void GetOriginalOrCurrent_ReturnsSnapshottedNull_WhenOriginalWasNull()
    {
        var holder = new Holder { Name = null };
        var store = new VanillaDefinitionSnapshotStore();

        store.SnapshotAndSet(holder, nameof(Holder.Name), "mutated");

        Assert.Null(store.GetOriginalOrCurrent<string?>(holder, nameof(Holder.Name)));
        Assert.True(store.TryGetOriginalValue<string>(holder, nameof(Holder.Name), out var original));
        Assert.Null(original);
    }

    [Fact]
    public void GetOriginalOrCurrent_FallsBackToCurrent_WhenNothingWasSnapshotted()
    {
        var holder = new Holder { Number = 7 };
        var store = new VanillaDefinitionSnapshotStore();
        Assert.Equal(7, store.GetOriginalOrCurrent<int>(holder, nameof(Holder.Number)));
    }

    [Fact]
    public void GetOriginalOrCurrent_ReturnsNonNullOriginal()
    {
        var holder = new Holder { Number = 7 };
        var store = new VanillaDefinitionSnapshotStore();
        store.SnapshotAndSet(holder, nameof(Holder.Number), 99);
        Assert.Equal(7, store.GetOriginalOrCurrent<int>(holder, nameof(Holder.Number)));
    }

    [Fact]
    public void RestoreAll_RetainsEntriesThatFailedToRestore_AndRetriesLater()
    {
        var fragile = new Fragile();
        var store = new VanillaDefinitionSnapshotStore();
        store.SnapshotAndSet(fragile, nameof(Fragile.Value), 5);

        fragile.FailOnSet = true;
        var first = store.RestoreAll();
        Assert.Equal(0, first.RestoredFields);
        var failure = Assert.Single(first.FailedRestores);
        Assert.Contains("restore refused", failure, StringComparison.Ordinal);
        Assert.Equal(1, store.Count);

        fragile.FailOnSet = false;
        var second = store.RestoreAll();
        Assert.Equal(1, second.RestoredFields);
        Assert.Empty(second.FailedRestores);
        Assert.Equal(0, store.Count);
        Assert.Equal(1, fragile.Value);
    }

    [Fact]
    public void PostRestoreActions_AreOneShot()
    {
        var holder = new Holder();
        var store = new VanillaDefinitionSnapshotStore();
        var runs = 0;

        store.SnapshotAndSet(holder, nameof(Holder.Number), 2);
        store.RegisterPostRestoreAction("a", () => runs++);
        store.RestoreAll();
        Assert.Equal(1, runs);

        store.SnapshotAndSet(holder, nameof(Holder.Number), 3);
        store.RestoreAll();
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task PostRestoreAction_MayReadTheStoreWithoutDeadlock()
    {
        var holder = new Holder();
        var store = new VanillaDefinitionSnapshotStore();
        var observed = -1;

        store.SnapshotAndSet(holder, nameof(Holder.Number), 2);
        store.RegisterPostRestoreAction("peek", () => observed = store.Count);

        await Task.Run(() => store.RestoreAll()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, observed);
    }

    [Fact]
    public void PostRestoreAction_Failure_IsReportedAndDoesNotStopOthers()
    {
        var holder = new Holder();
        var store = new VanillaDefinitionSnapshotStore();
        var ran = false;

        store.SnapshotAndSet(holder, nameof(Holder.Number), 2);
        store.RegisterPostRestoreAction("bad", () => throw new InvalidOperationException("nope"));
        store.RegisterPostRestoreAction("good", () => ran = true);

        var result = store.RestoreAll();
        Assert.True(ran);
        Assert.Contains(result.FailedRestores, f => f.StartsWith("PostRestore[bad]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentSnapshotAndRestore_DoesNotCorruptTheStore()
    {
        var store = new VanillaDefinitionSnapshotStore();
        var errors = new List<Exception>();
        using var stop = new CancellationTokenSource();

        var restorer = Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    store.RestoreAll();
                    _ = store.Count;
                }
            }
            catch (Exception ex)
            {
                lock (errors) { errors.Add(ex); }
            }
        });

        var writers = new Task[6];
        for (var t = 0; t < writers.Length; t++)
        {
            writers[t] = Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < 2000; i++)
                    {
                        var h = new Holder();
                        store.SnapshotAndSet(h, nameof(Holder.Number), i);
                        store.RegisterPostRestoreAction("k" + (i % 5), () => { });
                    }
                }
                catch (Exception ex)
                {
                    lock (errors) { errors.Add(ex); }
                }
            });
        }

        await Task.WhenAll(writers);
        await stop.CancelAsync();
        await restorer;
        store.RestoreAll();

        Assert.Empty(errors);
        Assert.Equal(0, store.Count);
    }
}

[Collection(LoggerTestGroup.Name)]
public sealed class BridgeLoggerHardeningTests
{
    private sealed class ThrowingListener : TraceListener
    {
        public override void Write(string? message) => throw new InvalidOperationException("listener exploded");

        public override void WriteLine(string? message) => throw new InvalidOperationException("listener exploded");
    }

    [Fact]
    public void Logger_NeverThrows_EvenWhenATraceListenerThrows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SE2PB_log_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = BridgeDiagnosticsLogger.CurrentLogPath;
        var listener = new ThrowingListener();
        try
        {
            BridgeDiagnosticsLogger.ConfigurePath(Path.Combine(dir, "x.log"));
            Trace.Listeners.Add(listener);

            var ex = Record.Exception(() =>
            {
                BridgeDiagnosticsLogger.Info("t", "info");
                BridgeDiagnosticsLogger.Warn("t", "warn", new InvalidOperationException("w"));
                BridgeDiagnosticsLogger.Error("t", "error", new InvalidOperationException("e"));
            });

            Assert.Null(ex);
            var content = File.ReadAllText(BridgeDiagnosticsLogger.CurrentLogPath);
            Assert.Contains("[ERROR] [t] error", content, StringComparison.Ordinal);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
            BridgeDiagnosticsLogger.ConfigurePath(previous);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Logger_WritesBracesLiterally()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SE2PB_log_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = BridgeDiagnosticsLogger.CurrentLogPath;
        try
        {
            BridgeDiagnosticsLogger.ConfigurePath(Path.Combine(dir, "x.log"));
            var ex = Record.Exception(() => BridgeDiagnosticsLogger.Info("t", "json {\"a\":1} {0} {"));
            Assert.Null(ex);
            Assert.Contains("json {\"a\":1} {0} {", File.ReadAllText(BridgeDiagnosticsLogger.CurrentLogPath), StringComparison.Ordinal);
        }
        finally
        {
            BridgeDiagnosticsLogger.ConfigurePath(previous);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Logger_RotatesAtTwoMegabytes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SE2PB_log_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = BridgeDiagnosticsLogger.CurrentLogPath;
        try
        {
            var path = Path.Combine(dir, "rot.log");
            BridgeDiagnosticsLogger.ConfigurePath(path);
            File.WriteAllText(path, new string('x', 2 * 1024 * 1024 + 10));

            BridgeDiagnosticsLogger.Info("t", "after rotation");

            Assert.True(File.Exists(path + ".bak"));
            var fresh = File.ReadAllText(path);
            Assert.Contains("after rotation", fresh, StringComparison.Ordinal);
            Assert.True(fresh.Length < 1024);
        }
        finally
        {
            BridgeDiagnosticsLogger.ConfigurePath(previous);
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
