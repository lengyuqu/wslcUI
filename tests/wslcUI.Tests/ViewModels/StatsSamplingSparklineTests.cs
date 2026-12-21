using System.Reflection;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class StatsSamplingSparklineTests
{
    private static readonly string IdA = "0123456789ab" + new string('a', 52);
    private static readonly string IdB = "fedcba987654" + new string('b', 52);
    private static readonly MethodInfo SampleOnce = typeof(StatsSamplingViewModel)
        .GetMethod("SampleOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task ConstructionAndSamplingDoNotRequireAUiThread()
    {
        await Task.Run(() =>
        {
            Assert.Null(SynchronizationContext.Current);
            var f = new Fixture();
            f.Live.Add(Container("app", IdA));
            f.Vm.SetTarget("app", IdA);
            f.Vm.IsSampling = true;
            f.Sample(Stat("app", IdA, cpu: 10, memoryMiB: 10));
            AssertCoordinates(f.Vm.CpuSparkPoints.Points, (0, 0), (296, 0));
            AssertCoordinates(f.Vm.MemSparkPoints.Points, (0, 0), (296, 0));
            Assert.Null(f.Error);
            f.Vm.Stop();
        });
    }

    [Fact]
    public void InitialStateAndSamplesPublishCoordinatesAndNotifications()
    {
        WithoutSynchronizationContext(() =>
        {
            var f = new Fixture();
            Assert.Empty(f.Vm.CpuSparkPoints.Points);
            Assert.Empty(f.Vm.MemSparkPoints.Points);
            Assert.Equal("（未选中容器）", f.Vm.SparkTargetName);
            Assert.Equal("选中一个容器后开始采样。", f.Vm.SparkSummary);

            f.Live.Add(Container("app", IdA));
            f.Vm.SetTarget("app", IdA);
            Assert.Empty(f.Vm.CpuSparkPoints.Points);
            Assert.Empty(f.Vm.MemSparkPoints.Points);
            var initialCpu = f.Vm.CpuSparkPoints;
            var initialMem = f.Vm.MemSparkPoints;
            var observed = new CoordinateNotifications(f.Vm);

            f.Vm.IsSampling = true;
            f.Sample(Stat("app", IdA, cpu: 10, memoryMiB: 10));
            var firstCpu = f.Vm.CpuSparkPoints;
            var firstMem = f.Vm.MemSparkPoints;
            Assert.NotSame(initialCpu, firstCpu);
            Assert.NotSame(initialMem, firstMem);
            Assert.Single(observed.Cpu);
            Assert.Single(observed.Mem);
            AssertCoordinates(observed.Cpu[0], (0, 0), (296, 0));
            AssertCoordinates(observed.Mem[0], (0, 0), (296, 0));
            Assert.Contains("样本 1", f.Vm.SparkSummary);

            // 两条曲线分别以各自最大值缩放，而不是互相共用量纲。
            f.Sample(Stat("app", IdA, cpu: 5, memoryMiB: 20));
            Assert.NotSame(firstCpu, f.Vm.CpuSparkPoints);
            Assert.NotSame(firstMem, f.Vm.MemSparkPoints);
            AssertCoordinates(firstCpu.Points, (0, 0), (296, 0));
            AssertCoordinates(firstMem.Points, (0, 0), (296, 0));
            Assert.Equal(2, observed.Cpu.Count);
            Assert.Equal(2, observed.Mem.Count);
            AssertCoordinates(observed.Cpu[1], (0, 0), (296, 18));
            AssertCoordinates(observed.Mem[1], (0, 18), (296, 0));
            AssertCoordinates(f.Vm.CpuSparkPoints.Points, (0, 0), (296, 18));
            AssertCoordinates(f.Vm.MemSparkPoints.Points, (0, 18), (296, 0));
            Assert.Contains("样本 2", f.Vm.SparkSummary);
            Assert.Null(f.Error);
            f.Vm.Stop();
        });
    }

    [Theory]
    [InlineData(0)] // 取消选择
    [InlineData(1)] // 当前容器消失，重验相同目标
    [InlineData(2)] // 同名容器以新 ID 重建
    [InlineData(3)] // 切换到无历史的另一个有效容器
    [InlineData(4)] // 壳主动清除失效历史
    public void LosingOrChangingTargetPublishesEmptyCoordinates(int scenario)
    {
        WithoutSynchronizationContext(() =>
        {
            var f = new Fixture();
            f.Live.Add(Container("app", IdA));
            f.Vm.SetTarget("app", IdA);
            f.Vm.IsSampling = true;
            f.Sample(Stat("app", IdA, cpu: 10, memoryMiB: 10));
            Assert.NotEmpty(f.Vm.CpuSparkPoints.Points);
            Assert.NotEmpty(f.Vm.MemSparkPoints.Points);
            var previousCpu = f.Vm.CpuSparkPoints;
            var previousMem = f.Vm.MemSparkPoints;
            var observed = new CoordinateNotifications(f.Vm);

            switch (scenario)
            {
                case 0:
                    f.Vm.SetTarget(null, null);
                    break;
                case 1:
                    f.Live.Clear();
                    f.Vm.SetTarget("app", IdA);
                    break;
                case 2:
                    f.Live[0] = Container("app", IdB);
                    f.Vm.SetTarget("app", IdB);
                    break;
                case 3:
                    f.Live.Add(Container("other", IdB));
                    f.Vm.SetTarget("other", IdB);
                    break;
                case 4:
                    f.Vm.ForgetContainer("app");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }

            Assert.Empty(f.Vm.CpuSparkPoints.Points);
            Assert.Empty(f.Vm.MemSparkPoints.Points);
            Assert.NotSame(previousCpu, f.Vm.CpuSparkPoints);
            Assert.NotSame(previousMem, f.Vm.MemSparkPoints);
            Assert.Single(observed.Cpu);
            Assert.Single(observed.Mem);
            Assert.Empty(observed.Cpu[0]);
            Assert.Empty(observed.Mem[0]);
            Assert.DoesNotContain("样本", f.Vm.SparkSummary);
            if (scenario == 3)
            {
                f.Vm.SetTarget("app", IdA);
                Assert.Equal(2, observed.Cpu.Count);
                Assert.Equal(2, observed.Mem.Count);
                AssertCoordinates(observed.Cpu[1], (0, 0), (296, 0));
                AssertCoordinates(observed.Mem[1], (0, 0), (296, 0));
                Assert.Contains("样本 1", f.Vm.SparkSummary);
            }
            Assert.Null(f.Error);
            f.Vm.Stop();
        });
    }

    [Fact]
    public void LateOldIdentityCannotRepopulateClearedCoordinates()
    {
        WithoutSynchronizationContext(() =>
        {
            var f = new Fixture();
            f.Live.Add(Container("app", IdA));
            f.Vm.SetTarget("app", IdA);
            f.Vm.IsSampling = true;
            f.Sample(Stat("app", IdA, cpu: 10, memoryMiB: 10));
            var old = f.BeginSample();

            f.Live[0] = Container("app", IdB);
            f.Vm.SetTarget("app", IdB);
            Assert.Empty(f.Vm.CpuSparkPoints.Points);
            Assert.Empty(f.Vm.MemSparkPoints.Points);
            f.Complete(old, Stat("app", IdA, cpu: 90, memoryMiB: 90));
            Assert.Empty(f.Vm.CpuSparkPoints.Points);
            Assert.Empty(f.Vm.MemSparkPoints.Points);
            Assert.DoesNotContain("样本", f.Vm.SparkSummary);

            f.Sample(Stat("app", IdB, cpu: 5, memoryMiB: 20));
            AssertCoordinates(f.Vm.CpuSparkPoints.Points, (0, 0), (296, 0));
            AssertCoordinates(f.Vm.MemSparkPoints.Points, (0, 0), (296, 0));
            Assert.Contains("样本 1", f.Vm.SparkSummary);
            Assert.Null(f.Error);
            f.Vm.Stop();
        });
    }

    private static void AssertCoordinates(IReadOnlyList<(double X, double Y)> actual,
        params (double X, double Y)[] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (var i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i]);
    }

    private static ContainerInfo Container(string name, string id) => new() { Name = name, Id = id };

    private static StatInfo Stat(string name, string id, double cpu, long memoryMiB) => new()
    {
        Container = name,
        ContainerId = id,
        HasNumbers = true,
        CpuPercent = cpu,
        MemUsedBytes = memoryMiB * 1024 * 1024,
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

    private sealed class CoordinateNotifications
    {
        public List<(double X, double Y)[]> Cpu { get; } = new();
        public List<(double X, double Y)[]> Mem { get; } = new();

        public CoordinateNotifications(StatsSamplingViewModel vm)
        {
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.CpuSparkPoints)) Cpu.Add(vm.CpuSparkPoints.Points.ToArray());
                if (args.PropertyName == nameof(vm.MemSparkPoints)) Mem.Add(vm.MemSparkPoints.Points.ToArray());
            };
        }
    }

    private sealed class Fixture
    {
        private readonly SamplingClientProxy _proxy;
        public List<ContainerInfo> Live { get; } = new();
        public StatsSamplingViewModel Vm { get; }
        public Exception? Error { get; private set; }

        public Fixture()
        {
            var client = DispatchProxy.Create<IWslcClient, SamplingClientProxy>();
            _proxy = (SamplingClientProxy)client;
            Vm = new StatsSamplingViewModel(client, () => Live);
            Vm.ErrorRaised += (_, error) => Error = error;
        }

        public Task BeginSample() => (Task)SampleOnce.Invoke(Vm, null)!;

        public void Complete(Task task, params StatInfo[] stats)
        {
            _proxy.Pending[^1].SetResult(stats);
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

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IWslcClient.GetStatsSnapshotAsync))
                throw new NotSupportedException(targetMethod?.Name);
            var completion = new TaskCompletionSource<IReadOnlyList<StatInfo>>();
            Pending.Add(completion);
            return completion.Task;
        }
    }
}
