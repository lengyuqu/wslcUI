using System.Reflection;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class StatsSamplingIdentityTests
{
    private static readonly string IdA = "0123456789ab" + new string('a', 52);
    private static readonly string IdB = "fedcba987654" + new string('b', 52);
    private static readonly MethodInfo SampleOnce = typeof(StatsSamplingViewModel)
        .GetMethod("SampleOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public void OldInFlightSnapshotIsRejectedAgainstLiveReplacementEvenWithoutForget()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);
            var old = fixture.BeginSample();

            fixture.Live.Clear();
            fixture.Live.Add(Container("app", IdB));
            fixture.Vm.SetTarget("app", IdB);
            fixture.Complete(old, Stat("app", IdA, 90));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);

            fixture.Sample(Stat("app", IdB, 5));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
            Assert.DoesNotContain("90", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void FirstSnapshotAfterReplacementCannotCreateAnOldIdentityBucket()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdB));
            fixture.Vm.SetTarget("app", IdB);
            fixture.Sample(Stat("app", IdA, 90));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);

            fixture.Sample(Stat("app", IdB, 5));
            fixture.Sample(Stat("app", IdA, 99));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
            Assert.DoesNotContain("99", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void LiveIdentityChangeRemovesOldHistoryBeforeAcceptingNewSamples()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);
            fixture.Sample(Stat("app", IdA, 90));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);

            fixture.Live[0] = Container("app", IdB);
            fixture.Vm.SetTarget("app", IdB);
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Sample(Stat("app", IdB, 5));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
            Assert.DoesNotContain("90", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void SettingSameTargetAgainRevalidatesChangedLiveIdentity()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);
            fixture.Sample(Stat("app", IdA, 90));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);

            fixture.Live[0] = Container("app", IdB);
            fixture.Vm.SetTarget("app", IdA);
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Vm.SetTarget("app", IdB);
            fixture.Sample(Stat("app", IdB, 5));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
            Assert.DoesNotContain("90", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void ShortAndFullIdsMatchInEitherDirectionWithoutLosingHistory()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            var shortId = IdA[..12].ToUpperInvariant();
            fixture.Live.Add(Container("app", shortId));
            fixture.Vm.SetTarget("app", shortId);
            fixture.Sample(Stat("app", IdA, 2));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);

            fixture.Live[0] = Container("app", IdA);
            fixture.Sample(Stat("app", shortId, 3));
            Assert.Contains("样本 2", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void ConflictingFullIdsUnderSameLiveShortPrefixNeverShareHistory()
    {
        WithoutSynchronizationContext(() =>
        {
            var conflictingId = IdA[..12] + new string('b', 52);
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA[..12]));
            fixture.Vm.SetTarget("app", IdA[..12]);
            fixture.Sample(Stat("app", IdA, 90));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);

            fixture.Sample(Stat("app", conflictingId, 5));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void MissingSnapshotIdIsSkippedAndMissingLiveIdClearsOldHistory()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);
            fixture.Sample(Stat("app", "", 90));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Sample(Stat("app", IdA, 5));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);

            fixture.Live[0] = Container("app", "");
            fixture.Sample(Stat("app", IdA, 6));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Live[0] = Container("app", IdA);
            fixture.Sample(Stat("app", IdA, 7));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void MissingProviderOrSelectedIdCannotDisplaySampling()
    {
        WithoutSynchronizationContext(() =>
        {
            var noProvider = new Fixture(withProvider: false);
            noProvider.Live.Add(Container("app", IdA));
            noProvider.Vm.SetTarget("app", IdA);
            noProvider.Sample(Stat("app", IdA, 5));
            Assert.DoesNotContain("样本", noProvider.Vm.SparkSummary);

            var noTargetId = new Fixture();
            noTargetId.Live.Add(Container("app", IdA));
            noTargetId.Vm.SetTarget("app"); // compatibility overload has no identity proof
            noTargetId.Sample(Stat("app", IdA, 5));
            Assert.DoesNotContain("样本", noTargetId.Vm.SparkSummary);
            noTargetId.Vm.SetTarget("app", IdA);
            Assert.Contains("样本 1", noTargetId.Vm.SparkSummary);
        });
    }

    [Fact]
    public void OldSelectedStatisticsRowCannotDisplayReplacementHistory()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdB));
            fixture.Vm.SetTarget("app", IdA);
            fixture.Sample(Stat("app", IdB, 5));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Vm.SetTarget("app", IdB);
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void DuplicateNamesOrIdsAndUnknownLiveIdAreRejected()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);

            fixture.Live.Add(Container("APP", IdB));
            fixture.Sample(Stat("app", IdA, 1));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Live[1] = Container("other", IdA);
            fixture.Sample(Stat("app", IdA, 2));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Live[1] = Container("other", IdA[..12] + new string('b', 52));
            fixture.Vm.SetTarget("app", IdA[..12]);
            fixture.Sample(Stat("app", IdA[..12], 2));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Vm.SetTarget("app", IdA);
            fixture.Live[1] = Container("other", "");
            fixture.Sample(Stat("app", IdA, 3));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Live.RemoveAt(1);
            fixture.Sample(Stat("app", IdA, 4), Stat("app", IdA, 5));
            Assert.DoesNotContain("样本", fixture.Vm.SparkSummary);
            fixture.Sample(Stat("app", IdA, 6));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
        });
    }

    [Fact]
    public void StopCancelsInFlightRequestEvenWhenCancellationCompletesItSynchronously()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            var errors = 0;
            fixture.Vm.ErrorRaised += (_, _) => errors++;
            var pending = fixture.BeginSample();
            var token = fixture.LastToken;
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);

            // The backend may complete inline inside CancellationTokenSource.Cancel().
            using var registration = token.Register(() => fixture.CancelPending(token));
            fixture.Vm.Stop();
            pending.GetAwaiter().GetResult();

            Assert.True(token.IsCancellationRequested);
            Assert.False(fixture.Vm.IsSampling);
            Assert.Equal(0, errors);
            fixture.Vm.Stop(); // idempotent even after synchronous completion
        });
    }

    [Fact]
    public void StopStillCancelsWhenPropertyNotificationThrows()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            var pending = fixture.BeginSample();
            var token = fixture.LastToken;
            using var registration = token.Register(() => fixture.CancelPending(token));
            fixture.Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StatsSamplingViewModel.IsSampling) && !fixture.Vm.IsSampling)
                    throw new InvalidOperationException("observer failed");
            };

            Assert.Throws<InvalidOperationException>(() => fixture.Vm.Stop());
            pending.GetAwaiter().GetResult();
            Assert.True(token.IsCancellationRequested);
        });
    }

    [Fact]
    public void RestartUsesFreshTokenAndIgnoresUncooperativeOldRequest()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            fixture.Live.Add(Container("app", IdA));
            fixture.Vm.SetTarget("app", IdA);
            fixture.Sample(Stat("app", IdA, 1));
            var firstToken = fixture.LastToken;
            var old = fixture.BeginSample();
            Assert.Equal(firstToken, fixture.LastToken);

            fixture.Vm.Stop();
            Assert.True(firstToken.IsCancellationRequested);
            // An ignoring backend can still use the token until its request completes.
            Assert.NotNull(firstToken.WaitHandle);
            fixture.Vm.IsSampling = true; // restart without a dispatcher timer
            Assert.True(fixture.BeginSample().IsCompleted); // retain the single-flight guard
            Assert.Equal(2, fixture.RequestCount);
            fixture.Complete(old, Stat("app", IdA, 99));
            Assert.Contains("样本 1", fixture.Vm.SparkSummary);
            Assert.DoesNotContain("99", fixture.Vm.SparkSummary);

            var current = fixture.BeginSample();
            var currentToken = fixture.LastToken;
            Assert.True(currentToken.CanBeCanceled);
            Assert.False(currentToken.IsCancellationRequested);
            Assert.NotEqual(firstToken, currentToken);
            fixture.Complete(current, Stat("app", IdA, 2));
            Assert.Contains("样本 2", fixture.Vm.SparkSummary);
            fixture.Vm.Stop();
            Assert.True(currentToken.IsCancellationRequested);
        });
    }

    [Fact]
    public void ErrorHandlerRestartDoesNotGetStoppedByOldFailure()
    {
        WithoutSynchronizationContext(() =>
        {
            var fixture = new Fixture();
            var errors = 0;
            fixture.Vm.ErrorRaised += (_, _) =>
            {
                errors++;
                fixture.Vm.Stop();
                fixture.Vm.IsSampling = true;
            };
            var old = fixture.BeginSample();
            var oldToken = fixture.LastToken;
            fixture.Fail(old, new InvalidOperationException("failure"));
            Assert.Equal(1, errors);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.True(fixture.Vm.IsSampling);

            var current = fixture.BeginSample();
            Assert.NotEqual(oldToken, fixture.LastToken);
            fixture.Complete(current);
            fixture.Vm.Stop();
        });
    }

    private static ContainerInfo Container(string name, string id) => new() { Name = name, Id = id };
    private static StatInfo Stat(string name, string id, double cpu) => new()
    {
        Container = name, ContainerId = id, HasNumbers = true, CpuPercent = cpu, MemUsedBytes = 1048576,
    };

    private static void WithoutSynchronizationContext(Action action)
    {
        var original = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            action();
        }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
    }

    private sealed class Fixture
    {
        public List<ContainerInfo> Live { get; } = new();
        public StatsSamplingViewModel Vm { get; }
        private readonly SamplingClientProxy _proxy;
        public CancellationToken LastToken => _proxy.Tokens[^1];
        public int RequestCount => _proxy.Pending.Count;

        public Fixture(bool withProvider = true)
        {
            var client = DispatchProxy.Create<IWslcClient, SamplingClientProxy>();
            _proxy = (SamplingClientProxy)client;
            Vm = withProvider
                ? new StatsSamplingViewModel(client, () => Live)
                : new StatsSamplingViewModel(client);
            Vm.IsSampling = true;
        }

        public Task BeginSample() => (Task)SampleOnce.Invoke(Vm, null)!;

        public void Complete(Task task, params StatInfo[] stats)
        {
            _proxy.Pending[^1].SetResult(stats);
            task.GetAwaiter().GetResult();
        }

        public void CancelPending(CancellationToken token) => _proxy.Pending[^1].SetCanceled(token);

        public void Fail(Task task, Exception error)
        {
            _proxy.Pending[^1].SetException(error);
            task.GetAwaiter().GetResult();
        }

        public void Sample(params StatInfo[] stats)
        {
            var task = BeginSample();
            Complete(task, stats);
        }
    }

    public class SamplingClientProxy : DispatchProxy
    {
        public List<TaskCompletionSource<IReadOnlyList<StatInfo>>> Pending { get; } = new();
        public List<CancellationToken> Tokens { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IWslcClient.GetStatsSnapshotAsync))
                throw new NotSupportedException(targetMethod?.Name);
            var completion = new TaskCompletionSource<IReadOnlyList<StatInfo>>();
            Tokens.Add((CancellationToken)args![0]!);
            Pending.Add(completion);
            return completion.Task;
        }
    }
}
