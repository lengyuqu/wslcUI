using System.Reflection;
using System.Collections.Specialized;
using System.Globalization;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

/// <summary>Exercises real VM continuations with a backend that deliberately ignores cancellation.</summary>
public class ContainerIdentityRaceTests
{
    private const string IdA = "0123456789ab";
    private const string IdB = "abcdef012345";
    private const string IdC = "fedcba987654";

    // With no SynchronizationContext, TaskCompletionSource resumes the VM inline. This
    // makes success, failure and finally ordering deterministic without sleeps or a UI loop.
    private static void WithoutSynchronizationContext(Action test)
    {
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { test(); }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
    }

    private static (MainViewModel Vm, ControlledClientProxy Backend) Create()
    {
        var client = DispatchProxy.Create<IWslcClient, ControlledClientProxy>();
        return (new MainViewModel(client), (ControlledClientProxy)client);
    }

    private static ContainerInfo Container(string name, string id) => new() { Name = name, Id = id, Status = "Running" };
    private static IReadOnlyList<ContainerMount> Mounts(string name) => new[] { new ContainerMount { Name = name, Type = "volume" } };

    [Fact]
    public void StableShortAndFullIdRetainsReferenceAndViewCollection()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, _) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                var original = Assert.Single(vm.Containers);
                var view = vm.FilteredContainers;
                var changes = new List<NotifyCollectionChangedAction>();
                view.CollectionChanged += (_, e) => changes.Add(e.Action);
                vm.SelectedContainer = original;
                vm.SetBulkSelection(new[] { "web" });
                original.Mounts = Mounts("data");
                original.MountsLoaded = true;

                vm.UpdateContainersInPlace(new[] { Container("web", IdA + new string('c', 52)) });
                Assert.Same(original, Assert.Single(vm.Containers));
                Assert.Same(view, vm.FilteredContainers);
                Assert.Empty(changes);
                Assert.Same(original, vm.SelectedContainer);
                Assert.Contains("web", vm.SelectedNames);
                Assert.True(original.MountsLoaded);
            }
        });
    }

    [Fact]
    public void FullIdWitnessSurvivesShortSnapshotAndRejectsConflictingFullId()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                var fullA = IdA + new string('a', 52);
                var fullB = IdA + new string('b', 52);
                vm.UpdateContainersInPlace(new[] { Container("web", fullA) });
                var old = Assert.Single(vm.Containers);
                vm.SelectedContainer = old;
                old.Mounts = Mounts("old");
                old.MountsLoaded = true;
                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                Assert.Same(old, Assert.Single(vm.Containers));
                Assert.Equal(fullA, old.Id);
                vm.UpdateContainersInPlace(new[] { Container("web", fullB) });
                var replacement = Assert.Single(vm.Containers);
                Assert.NotSame(old, replacement);
                Assert.Equal(fullB, replacement.Id);
                Assert.Null(vm.SelectedContainer);
                Assert.False(replacement.MountsLoaded);
                Assert.True(backend.Inspects[0].Token.IsCancellationRequested);
            }
        });
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", "0123456789ab")]
    [InlineData("0123456789ab", "")]
    [InlineData("123", "123")]
    [InlineData("0123456789ab", "012345 6789ab")]
    [InlineData("0123456789ab", "abcdef012345")]
    public void UntrustedOrChangedIdReplacesInstanceAndDropsOldState(string before, string after)
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, _) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", before) });
                var old = Assert.Single(vm.Containers);
                old.Mounts = Mounts("data");
                old.MountsLoaded = true;
                old.HasStats = true;
                old.Cpu = "42%";
                vm.Stats.Add(new StatInfo { Container = "web", Cpu = "42%" });
                var volume = new VolumeInfo { Name = "data" };
                vm.VolumePage.SelectedItem = volume;
                Assert.Equal(new[] { "web" }, volume.UsedBy);
                vm.SelectedContainer = old;
                vm.SetBulkSelection(new[] { "web" });
                var view = vm.FilteredContainers;
                var changes = new List<NotifyCollectionChangedAction>();
                view.CollectionChanged += (_, e) => changes.Add(e.Action);

                vm.UpdateContainersInPlace(new[] { Container("web", after) });
                var replacement = Assert.Single(vm.Containers);
                Assert.NotSame(old, replacement);
                Assert.Same(view, vm.FilteredContainers);
                Assert.Equal(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }, changes);
                Assert.DoesNotContain(old, view);
                Assert.Null(vm.SelectedContainer);
                Assert.Empty(vm.SelectedNames);
                Assert.Empty(vm.Stats);
                Assert.False(replacement.MountsLoaded);
                Assert.Empty(replacement.Mounts);
                Assert.False(replacement.HasStats);
                Assert.Empty(volume.UsedBy);
                Assert.Equal(1, VolumeReverseMapping.Match(vm.Containers, "data").NotInspected);
            }
        });
    }

    [Fact]
    public void SharedShortPrefixAcrossDifferentNamesIsAmbiguous()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, _) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                var old = Assert.Single(vm.Containers);
                vm.UpdateContainersInPlace(new[]
                {
                    Container("web", IdA + new string('a', 52)),
                    Container("other", IdA + new string('b', 52)),
                });
                Assert.NotSame(old, vm.Containers.Single(c => c.Name == "web"));
            }
        });
    }

    [Fact]
    public void ShortIncomingIdAmbiguousAgainstTwoOldFullIdsIsNotReused()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, _) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[]
                {
                    Container("web", IdA + new string('a', 52)),
                    Container("other", IdA + new string('b', 52)),
                });
                var old = vm.Containers.Single(c => c.Name == "web");
                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                Assert.NotSame(old, Assert.Single(vm.Containers));
            }
        });
    }

    [Fact]
    public void DuplicateNamesNeverRetainAConflictingOldInstance()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, _) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                var old = Assert.Single(vm.Containers);
                vm.UpdateContainersInPlace(new[] { Container("web", IdA), Container("web", IdB) });
                Assert.NotSame(old, Assert.Single(vm.Containers));
            }
        });
    }

    [Fact]
    public void ExactDuplicateNamesAreUntrustedUntilAUniqueSnapshotReturns()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA), Container("web", IdB) });
                var ambiguous = Assert.Single(vm.Containers);
                Assert.Equal("", ambiguous.Id);
                vm.SelectedContainer = ambiguous;
                vm.IsLogPaneOpen = true;
                vm.SetBulkSelection(new[] { "web" });
                Assert.False(vm.CanActOnContainer);
                Assert.False(vm.CanAttachContainer);
                Assert.False(vm.CanBulkStop);
                Assert.False(vm.CanBulkDelete);
                Assert.Empty(backend.Inspects);
                Assert.Empty(backend.Logs);
                vm.ShowLogsCommand.Execute(null);
                vm.StopCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                vm.DeleteContainerCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                vm.BulkDeleteCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.Empty(backend.ContainerChanges);
                Assert.Empty(backend.Logs);

                vm.UpdateContainersInPlace(new[] { Container("web", IdA) });
                var unique = Assert.Single(vm.Containers);
                Assert.NotSame(ambiguous, unique);
                vm.SelectedContainer = unique;
                Assert.True(vm.CanActOnContainer);
                Assert.True(vm.CanAttachContainer);
                Assert.Single(backend.Inspects);
                Assert.Single(backend.Logs);
            }
        });
    }

    [Fact]
    public void FoldedDuplicateNamesDoNotHideIdCollisionWithAnotherName()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[]
                {
                    Container("web", IdA), Container("web", IdB), Container("db", IdA),
                });
                var db = vm.Containers.Single(c => c.Name == "db");
                Assert.Empty(db.Id);
                vm.SelectedContainer = db;
                vm.IsLogPaneOpen = true;
                vm.SetBulkSelection(new[] { "db" });
                Assert.False(vm.CanActOnContainer);
                Assert.False(vm.CanBulkDelete);
                vm.StopCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                vm.BulkDeleteCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.Empty(backend.ContainerChanges);
                Assert.Empty(backend.Inspects);
                Assert.Empty(backend.Logs);

                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    new StatInfo { Container = "db", ContainerId = IdA, Cpu = "90.0%" },
                });
                refresh.GetAwaiter().GetResult();
                Assert.Empty(vm.Stats);
                Assert.False(db.HasStats);
                Assert.Equal("—", vm.DashboardCpuTotalText);
            }
        });
    }

    [Fact]
    public void CaseInsensitiveDuplicateNamesDisableBothActionTargets()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA), Container("WEB", IdB) });
                foreach (var item in vm.Containers)
                {
                    vm.SelectedContainer = item;
                    Assert.False(vm.CanActOnContainer);
                    Assert.False(vm.CanAttachContainer);
                }
                vm.SetBulkSelection(new[] { "web", "WEB" });
                Assert.False(vm.CanBulkStop);
                Assert.False(vm.CanBulkDelete);
                vm.StopCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                vm.BulkDeleteCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.Empty(backend.ContainerChanges);
                Assert.Empty(backend.Inspects);
            }
        });
    }

    [Fact]
    public void InspectIgnoresCanceledFailureAndSuccessAcrossAtoBtoA()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA), Container("b", IdB) });
                var a = vm.Containers.Single(c => c.Name == "a");
                var b = vm.Containers.Single(c => c.Name == "b");
                vm.SelectedContainer = a;
                vm.SelectedContainer = b;
                vm.SelectedContainer = a;
                Assert.Equal(3, backend.Inspects.Count);
                Assert.Equal(new[] { IdA, IdB, IdA }, backend.Inspects.Select(x => x.Query));
                Assert.True(backend.Inspects[0].Token.IsCancellationRequested);
                Assert.True(backend.Inspects[1].Token.IsCancellationRequested);

                backend.Inspects[0].Completion.SetException(new InvalidOperationException("obsolete"));
                Assert.False(a.MountsFailed);
                Assert.False(a.MountsLoaded);
                Assert.False(b.MountsLoaded);
                backend.Inspects[2].Completion.SetResult(Mounts("correct"));
                backend.Inspects[1].Completion.SetResult(Mounts("wrong"));
                Assert.True(a.MountsLoaded);
                Assert.Equal("correct", Assert.Single(a.Mounts).Name);
                Assert.False(b.MountsLoaded);
            }
        });
    }

    [Fact]
    public void InspectFailureRemainsUninspectedAndCanBeRetried()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var a = Assert.Single(vm.Containers);
                vm.SelectedContainer = a;
                backend.Inspects[0].Completion.SetException(new InvalidOperationException("offline"));
                Assert.True(a.MountsFailed);
                Assert.False(a.MountsLoaded);
                Assert.False(a.IsMountEmpty);
                Assert.Equal(1, VolumeReverseMapping.Match(vm.Containers, "data").NotInspected);
                vm.RetryContainerMountsCommand.Execute(null);
                Assert.False(a.MountsFailed);
                Assert.True(a.IsMountLoading);
                backend.Inspects[1].Completion.SetResult(Mounts("data"));
                Assert.True(a.MountsLoaded);
                Assert.Equal(new[] { "a" }, VolumeReverseMapping.Match(vm.Containers, "data").UsedBy);
            }
        });
    }

    [Fact]
    public void SameNameRecreationRejectsOldInspectAndLogs()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var old = Assert.Single(vm.Containers);
                vm.SelectedContainer = old;
                vm.IsLogPaneOpen = true;
                vm.UpdateContainersInPlace(new[] { Container("a", IdB) });
                var replacement = Assert.Single(vm.Containers);
                vm.SelectedContainer = replacement;
                Assert.Equal(new[] { IdA, IdB }, backend.Inspects.Select(x => x.Query));
                Assert.Equal(new[] { IdA, IdB }, backend.Logs.Select(x => x.Query));
                backend.Inspects[0].Completion.SetResult(Mounts("obsolete"));
                backend.Logs[0].Completion.SetResult("obsolete logs");
                Assert.False(replacement.MountsLoaded);
                Assert.DoesNotContain("obsolete", vm.Logs);
                backend.Inspects[1].Completion.SetResult(Mounts("new"));
                backend.Logs[1].Completion.SetResult("new logs");
                Assert.Equal("new", Assert.Single(replacement.Mounts).Name);
                Assert.Equal("new logs", vm.Logs);
            }
        });
    }

    [Fact]
    public void ExternallyRecreatedSameNameCannotSupplyReplacementMountsOrLogs()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var old = Assert.Single(vm.Containers);
                // Backend A disappears and a new B takes its name; the local list has
                // not yet received any refresh. The stub resolves the name to B, but
                // returns not-found for the captured old ID.
                backend.ExternalReplacementExists = true;
                vm.SelectedContainer = old;
                vm.IsLogPaneOpen = true;

                Assert.Equal(IdA, Assert.Single(backend.Inspects).Query);
                Assert.Equal(IdA, Assert.Single(backend.Logs).Query);
                Assert.False(old.MountsLoaded);
                Assert.False(old.IsMountEmpty);
                Assert.True(old.MountsFailed);
                Assert.Equal(1, VolumeReverseMapping.Match(vm.Containers, "replacement-volume").NotInspected);
                Assert.DoesNotContain("replacement", vm.Logs);
            }
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("012345 6789ab")]
    public void UnreliableIdNeverStartsInspectOrLogs(string id)
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", id) });
                var old = Assert.Single(vm.Containers);
                vm.SelectedContainer = old;
                vm.IsLogPaneOpen = true;

                Assert.Empty(backend.Inspects);
                Assert.Empty(backend.Logs);
                Assert.False(old.MountsLoaded);
                Assert.False(old.IsMountEmpty);
                Assert.Equal(1, VolumeReverseMapping.Match(vm.Containers, "data").NotInspected);
            }
        });
    }

    [Fact]
    public void AmbiguousIdNeverStartsInspectOrLogs()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA), Container("b", IdA) });
                var target = vm.Containers.Single(c => c.Name == "a");
                vm.SelectedContainer = target;
                vm.IsLogPaneOpen = true;

                Assert.Empty(backend.Inspects);
                Assert.Empty(backend.Logs);
                Assert.False(target.MountsLoaded);
                Assert.False(target.IsMountEmpty);
            }
        });
    }

    [Fact]
    public void ClosedDrawerDoesNotReadAndCanceledRequestsCannotOverwriteNewSelection()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA), Container("b", IdB) });
                var a = vm.Containers.Single(c => c.Name == "a");
                var b = vm.Containers.Single(c => c.Name == "b");
                vm.SelectedContainer = a;
                vm.SelectedContainer = b;
                Assert.Empty(backend.Logs);
                vm.IsLogPaneOpen = true;
                vm.SelectedContainer = a;
                vm.SelectedContainer = b;
                Assert.Equal(new[] { IdB, IdA, IdB }, backend.Logs.Select(x => x.Query));
                backend.Logs[0].Completion.SetException(new InvalidOperationException("old failure"));
                Assert.False(vm.IsInfoBarOpen);
                Assert.Equal("", vm.Logs);
                backend.Logs[2].Completion.SetResult("new b");
                backend.Logs[1].Completion.SetResult("old a");
                Assert.Equal("new b", vm.Logs);
                vm.ShowLogsCommand.Execute(null);
                Assert.Equal(4, backend.Logs.Count);
                vm.IsLogPaneOpen = false;
                backend.Logs[3].Completion.SetResult("late b");
                Assert.NotEqual("late b", vm.Logs);
                vm.SelectedContainer = a;
                Assert.Equal(4, backend.Logs.Count);
            }
        });
    }

    [Theory]
    [InlineData(IdB)]
    [InlineData("")]
    public void SnapshotRejectsReplacementAndMissingIdsWithoutDroppingOtherValidRows(string untrustedId)
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA), Container("c", IdC) });
                var old = vm.Containers.Single(c => c.Name == "a");
                var valid = vm.Containers.Single(c => c.Name == "c");
                old.HasStats = true;
                old.Cpu = "2.0%";

                // The backend has recreated a as B, but the container-list refresh
                // has not happened locally. A missing ID is equally unverifiable.
                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    new StatInfo { Container = "a", ContainerId = untrustedId, Cpu = "90.0%" },
                    new StatInfo { Container = "c", ContainerId = IdC, Cpu = "7.0%" },
                });
                refresh.GetAwaiter().GetResult();

                var row = Assert.Single(vm.Stats);
                Assert.Equal("c", row.Container);
                Assert.Equal(IdC, row.ContainerId);
                Assert.Equal("c", Assert.Single(vm.StatsPage.Items).Container);
                Assert.True(vm.HasDashboardStats);
                Assert.Equal(7d, double.Parse(vm.DashboardCpuTotalText.TrimEnd('%'), CultureInfo.CurrentCulture));
                Assert.True(vm.IsInfoBarOpen);
                Assert.Contains("身份", vm.InfoMessage);
                Assert.Contains("已忽略", vm.InfoMessage);
                Assert.False(old.HasStats);
                Assert.Equal("—", old.Cpu);
                Assert.True(valid.HasStats);
                Assert.Equal("7.0%", valid.Cpu);
            }
        });
    }

    [Fact]
    public void SnapshotContainingOnlySameNameReplacementShowsNoKnownStats()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var old = Assert.Single(vm.Containers);
                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    new StatInfo { Container = "a", ContainerId = IdB, Cpu = "90.0%" },
                });
                refresh.GetAwaiter().GetResult();

                Assert.Empty(vm.Stats);
                Assert.Empty(vm.StatsPage.Items);
                Assert.False(vm.HasDashboardStats);
                Assert.Equal("—", vm.DashboardCpuTotalText);
                Assert.True(vm.IsInfoBarOpen);
                Assert.False(old.HasStats);
            }
        });
    }

    [Fact]
    public void DuplicateStatsRowsAreExcludedFromListContainerAndDashboard()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA), Container("db", IdB) });
                var web = vm.Containers.Single(c => c.Name == "web");
                var db = vm.Containers.Single(c => c.Name == "db");
                web.HasStats = true;
                web.Cpu = "12.0%";
                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    new StatInfo { Container = "web", ContainerId = IdA, Cpu = "25.0%" },
                    new StatInfo { Container = "WEB", ContainerId = IdA + new string('a', 52), Cpu = "30.0%" },
                    new StatInfo { Container = "db", ContainerId = IdB, Cpu = "7.0%" },
                });
                refresh.GetAwaiter().GetResult();
                Assert.Equal("db", Assert.Single(vm.Stats).Container);
                Assert.Equal("db", Assert.Single(vm.StatsPage.Items).Container);
                Assert.False(web.HasStats);
                Assert.Equal("—", web.Cpu);
                Assert.True(db.HasStats);
                Assert.Equal(7d, double.Parse(vm.DashboardCpuTotalText.TrimEnd('%'), CultureInfo.CurrentCulture));
                Assert.Contains("2 行", vm.InfoMessage);
            }
        });
    }

    [Fact]
    public void SnapshotDropsCaseInsensitiveNameCollisionInsteadOfBackfillingBothContainers()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[]
                {
                    Container("web", IdA), Container("WEB", IdB), Container("db", IdC),
                });

                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    // Although the ID matches web, the case-insensitive name is
                    // shared by two live containers and must not be used as a key.
                    new StatInfo { Container = "web", ContainerId = IdA, Cpu = "90.0%" },
                    new StatInfo { Container = "db", ContainerId = IdC, Cpu = "7.0%" },
                });
                refresh.GetAwaiter().GetResult();

                Assert.Equal(IdC, Assert.Single(vm.Stats).ContainerId);
                Assert.Equal(IdC, Assert.Single(vm.StatsPage.Items).ContainerId);
                Assert.Equal(7d, double.Parse(vm.DashboardCpuTotalText.TrimEnd('%'), CultureInfo.CurrentCulture));
                Assert.True(vm.HasDashboardStats);
                Assert.True(vm.IsInfoBarOpen);
                foreach (var id in new[] { IdA, IdB })
                {
                    var ambiguous = vm.Containers.Single(c => c.Id == id);
                    Assert.False(ambiguous.HasStats);
                    Assert.Equal("—", ambiguous.Cpu);
                }
                var other = vm.Containers.Single(c => c.Id == IdC);
                Assert.True(other.HasStats);
                Assert.Equal("7.0%", other.Cpu);
            }
        });
    }

    [Fact]
    public void ExistingSnapshotIsInvalidatedWhenContainerListGainsCaseInsensitiveNameCollision()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("web", IdA), Container("db", IdC) });
                var refresh = vm.RefreshStatsAsync();
                Assert.Single(backend.StatsRequests).SetResult(new[]
                {
                    new StatInfo { Container = "web", ContainerId = IdA, Cpu = "90.0%" },
                    new StatInfo { Container = "db", ContainerId = IdC, Cpu = "7.0%" },
                });
                refresh.GetAwaiter().GetResult();
                Assert.Equal(2, vm.Stats.Count);
                Assert.True(vm.Containers.Single(c => c.Id == IdA).HasStats);
                Assert.Equal("90.0%", vm.Containers.Single(c => c.Id == IdA).Cpu);

                // No new stats request: the stored snapshot must be revalidated
                // synchronously as soon as another case-insensitive name appears.
                vm.UpdateContainersInPlace(new[]
                {
                    Container("web", IdA), Container("WEB", IdB), Container("db", IdC),
                });

                Assert.Single(backend.StatsRequests);
                Assert.Equal(IdC, Assert.Single(vm.Stats).ContainerId);
                Assert.Equal(IdC, Assert.Single(vm.StatsPage.Items).ContainerId);
                Assert.Equal(7d, double.Parse(vm.DashboardCpuTotalText.TrimEnd('%'), CultureInfo.CurrentCulture));
                Assert.True(vm.HasDashboardStats);
                foreach (var id in new[] { IdA, IdB })
                {
                    var ambiguous = vm.Containers.Single(c => c.Id == id);
                    Assert.False(ambiguous.HasStats);
                    Assert.Equal("—", ambiguous.Cpu);
                }
                var other = vm.Containers.Single(c => c.Id == IdC);
                Assert.True(other.HasStats);
                Assert.Equal("7.0%", other.Cpu);
            }
        });
    }

    [Fact]
    public void SamplingDiscardsOldDataAndErrorAfterRecreation()
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var sampling = vm.Sampling;
                sampling.IsSampling = true;
                sampling.SetTarget("a", IdA);
                var invoke = typeof(StatsSamplingViewModel).GetMethod("SampleOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var initial = (Task)invoke.Invoke(sampling, null)!;
                backend.Snapshots[0].SetResult(new[] { new StatInfo { Container = "a", ContainerId = IdA, HasNumbers = true, CpuPercent = 5, MemUsedBytes = 1048576 } });
                initial.GetAwaiter().GetResult();
                Assert.Contains("样本 1", sampling.SparkSummary);
                var old = (Task)invoke.Invoke(sampling, null)!;
                vm.UpdateContainersInPlace(new[] { Container("a", IdB) });
                backend.Snapshots[1].SetResult(new[] { new StatInfo { Container = "a", ContainerId = IdA, HasNumbers = true, CpuPercent = 90 } });
                old.GetAwaiter().GetResult();
                Assert.DoesNotContain("样本", sampling.SparkSummary);
                var oldFailure = (Task)invoke.Invoke(sampling, null)!;
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                backend.Snapshots[2].SetException(new InvalidOperationException("obsolete sample"));
                oldFailure.GetAwaiter().GetResult();
                Assert.True(sampling.IsSampling);
                Assert.False(vm.IsInfoBarOpen);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoppedSamplingRejectsOldCompletionAfterRestart(bool staleFails)
    {
        WithoutSynchronizationContext(() =>
        {
            var (vm, backend) = Create();
            using (vm)
            {
                vm.UpdateContainersInPlace(new[] { Container("a", IdA) });
                var sampling = vm.Sampling;
                sampling.SetTarget("a", IdA);
                sampling.IsSampling = true;
                var invoke = typeof(StatsSamplingViewModel).GetMethod("SampleOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var previous = (Task)invoke.Invoke(sampling, null)!;
                sampling.Stop();
                // Equivalent state transition without relying on a UI dispatcher timer.
                sampling.IsSampling = true;
                if (staleFails)
                    backend.Snapshots[0].SetException(new InvalidOperationException("old failure"));
                else
                    backend.Snapshots[0].SetResult(new[] { new StatInfo { Container = "a", ContainerId = IdA, HasNumbers = true, CpuPercent = 99 } });
                previous.GetAwaiter().GetResult();
                Assert.DoesNotContain("样本", sampling.SparkSummary);
                Assert.True(sampling.IsSampling);
                Assert.False(vm.IsInfoBarOpen);
            }
        });
    }

    public class ControlledClientProxy : DispatchProxy
    {
        public record Pending<T>(string Query, CancellationToken Token, TaskCompletionSource<T> Completion);
        public List<Pending<IReadOnlyList<ContainerMount>>> Inspects { get; } = new();
        public List<Pending<string>> Logs { get; } = new();
        public List<string> ContainerChanges { get; } = new();
        public List<TaskCompletionSource<IReadOnlyList<StatInfo>>> StatsRequests { get; } = new();
        public List<TaskCompletionSource<IReadOnlyList<StatInfo>>> Snapshots { get; } = new();
        public bool ExternalReplacementExists { get; set; }
        private readonly FakeWslcClient _fallback = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!;
            var input = args!;
            if (method.Name is nameof(IWslcClient.StartAsync) or nameof(IWslcClient.StopAsync)
                or nameof(IWslcClient.RestartAsync) or nameof(IWslcClient.DeleteContainerAsync))
            {
                ContainerChanges.Add((string)input[0]!);
                return Task.CompletedTask;
            }
            if (method.Name == nameof(IWslcClient.InspectContainerAsync))
            {
                var pending = new Pending<IReadOnlyList<ContainerMount>>((string)input[0]!, (CancellationToken)input[1]!, new());
                Inspects.Add(pending);
                if (ExternalReplacementExists)
                {
                    if (pending.Query == "a") pending.Completion.SetResult(Mounts("replacement-volume"));
                    else pending.Completion.SetException(new InvalidOperationException("old container not found"));
                }
                return pending.Completion.Task;
            }
            if (method.Name == nameof(IWslcClient.GetLogsAsync))
            {
                var pending = new Pending<string>((string)input[0]!, (CancellationToken)input[1]!, new());
                Logs.Add(pending);
                if (ExternalReplacementExists)
                {
                    if (pending.Query == "a") pending.Completion.SetResult("replacement logs");
                    else pending.Completion.SetException(new InvalidOperationException("old container not found"));
                }
                return pending.Completion.Task;
            }
            if (method.Name == nameof(IWslcClient.GetStatsAsync))
            {
                var completion = new TaskCompletionSource<IReadOnlyList<StatInfo>>();
                StatsRequests.Add(completion);
                return completion.Task;
            }
            if (method.Name == nameof(IWslcClient.GetStatsSnapshotAsync))
            {
                var completion = new TaskCompletionSource<IReadOnlyList<StatInfo>>();
                Snapshots.Add(completion);
                return completion.Task;
            }
            return method.Invoke(_fallback, input);
        }
    }
}
