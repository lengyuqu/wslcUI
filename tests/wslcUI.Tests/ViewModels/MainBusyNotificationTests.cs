using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class MainBusyNotificationTests
{
    private static object? Call(MainViewModel vm, string name, params object?[] args)
    {
        try
        {
            return typeof(MainViewModel).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static bool Begin(MainViewModel vm, string kind, object owner) => kind switch
    {
        "operation" => (bool)Call(vm, "TryBeginOp", CancellationToken.None)!,
        "event" => vm.TryBeginEventRefresh(),
        "page" => BeginPage(vm, owner),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static bool BeginPage(MainViewModel vm, object owner)
    {
        Call(vm, "SetPageBusy", owner, true);
        return true;
    }

    private static void End(MainViewModel vm, string kind, object owner)
    {
        switch (kind)
        {
            case "operation": Call(vm, "EndOp"); break;
            case "event": vm.EndEventRefresh(); break;
            case "page": Call(vm, "SetPageBusy", owner, false); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static bool AccessBusy(MainViewModel vm) => ((IResourceAccess)vm).IsBusy;

    [Theory]
    [InlineData("operation", true)]
    [InlineData("operation", false)]
    [InlineData("event", true)]
    [InlineData("event", false)]
    [InlineData("page", true)]
    [InlineData("page", false)]
    public void BeginNotificationFailureReleasesClaim(string kind, bool changing)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var owner = new object();
        var failure = new InvalidOperationException("begin notification");
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy) throw failure;
        };
        PropertyChangedEventHandler after = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) throw failure;
        };
        if (changing) vm.PropertyChanging += before;
        else vm.PropertyChanged += after;

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => Begin(vm, kind, owner)));
        vm.PropertyChanging -= before;
        vm.PropertyChanged -= after;
        Assert.False(vm.IsBusy);
        Assert.False(AccessBusy(vm));
        Assert.True(Begin(vm, kind, owner));
        End(vm, kind, owner);
        Assert.False(AccessBusy(vm));
    }

    [Theory]
    [InlineData("operation", true)]
    [InlineData("operation", false)]
    [InlineData("event", true)]
    [InlineData("event", false)]
    [InlineData("page", true)]
    [InlineData("page", false)]
    public void EndNotificationFailureClearsValueAndClaim(string kind, bool changing)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var owner = new object();
        Assert.True(Begin(vm, kind, owner));
        var failure = new InvalidOperationException("end notification");
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) throw failure;
        };
        PropertyChangedEventHandler after = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy) throw failure;
        };
        if (changing) vm.PropertyChanging += before;
        else vm.PropertyChanged += after;

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => End(vm, kind, owner)));
        vm.PropertyChanging -= before;
        vm.PropertyChanged -= after;
        Assert.False(vm.IsBusy);
        Assert.False(AccessBusy(vm));
        Assert.True(Begin(vm, kind, owner));
        End(vm, kind, owner);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("event")]
    [InlineData("page")]
    public void RollbackExceptionDoesNotReplaceBeginException(string kind)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var owner = new object();
        var original = new InvalidOperationException("begin");
        var rollback = new InvalidOperationException("rollback");
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy)) throw vm.IsBusy ? original : rollback;
        };
        vm.PropertyChanged += handler;
        Assert.Same(original, Assert.Throws<InvalidOperationException>(() => Begin(vm, kind, owner)));
        vm.PropertyChanged -= handler;
        Assert.False(vm.IsBusy);
        Assert.False(AccessBusy(vm));
        Assert.True(Begin(vm, kind, owner));
        End(vm, kind, owner);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("event")]
    [InlineData("page")]
    public void RollbackChangingFailureStillResetsBusyAndPreservesBeginError(string kind)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var owner = new object();
        var original = new InvalidOperationException("begin");
        var rollback = new InvalidOperationException("rollback");
        PropertyChangedEventHandler after = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) throw original;
        };
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) throw rollback;
        };
        vm.PropertyChanged += after;
        vm.PropertyChanging += before;
        Assert.Same(original, Assert.Throws<InvalidOperationException>(() => Begin(vm, kind, owner)));
        vm.PropertyChanged -= after;
        vm.PropertyChanging -= before;
        Assert.False(vm.IsBusy);
        Assert.False(AccessBusy(vm));
        Assert.True(Begin(vm, kind, owner));
        End(vm, kind, owner);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RefreshStatusNotificationFailureReleasesClaim(bool allResources, bool changing)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var failure = new InvalidOperationException("status notification");
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Status)) throw failure;
        };
        PropertyChangedEventHandler after = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Status)) throw failure;
        };
        if (changing) vm.PropertyChanging += before;
        else vm.PropertyChanged += after;

        Task Refresh() => allResources ? (Task)Call(vm, "RefreshAllAsync")! : vm.RefreshStatsAsync();
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(Refresh));
        vm.PropertyChanging -= before;
        vm.PropertyChanged -= after;
        Assert.False(vm.IsBusy);
        Assert.False(AccessBusy(vm));
        Assert.True(vm.TryBeginEventRefresh());
        vm.EndEventRefresh();
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("event")]
    [InlineData("page")]
    public void ReleaseNotificationCannotReenterBusyGate(string kind)
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var owner = new object();
        Assert.True(Begin(vm, kind, owner));
        bool? admitted = null;
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy)
            {
                admitted = vm.TryBeginEventRefresh();
                // A duplicate release in the callback must not clear a claim.
                End(vm, kind, owner);
            }
        };
        vm.PropertyChanged += handler;
        End(vm, kind, owner);
        vm.PropertyChanged -= handler;
        Assert.Equal(false, admitted);
        Assert.False(AccessBusy(vm));
        Assert.True(vm.TryBeginEventRefresh());
        vm.EndEventRefresh();
    }

    [Fact]
    public void DifferentOwnersCannotReleaseEachOthersClaim()
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        var page = new object();
        var otherPage = new object();
        Assert.True(Begin(vm, "operation", page));
        vm.EndEventRefresh();
        End(vm, "page", page);
        Assert.True(AccessBusy(vm));
        End(vm, "operation", page);

        Assert.True(Begin(vm, "event", page));
        End(vm, "operation", page);
        Assert.True(AccessBusy(vm));
        vm.EndEventRefresh();

        Assert.True(Begin(vm, "page", page));
        End(vm, "page", otherPage);
        vm.EndEventRefresh();
        Assert.True(AccessBusy(vm));
        End(vm, "page", page);
        Assert.False(AccessBusy(vm));
    }

    [Fact]
    public void IdleRepairReenablesImageAndBuildProjections()
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        vm.ImagesPage.PullReference = "example:latest";
        vm.Build.BuildContext = "context";
        Assert.True(vm.ImagesPage.CanPull);
        Assert.True(vm.Build.CanBuild);

        Assert.True(vm.TryBeginEventRefresh());
        Assert.False(vm.ImagesPage.CanPull);
        Assert.False(vm.Build.CanBuild);
        vm.EndEventRefresh();
        Assert.True(vm.ImagesPage.CanPull);
        Assert.True(vm.Build.CanBuild);
    }

    [Fact]
    public void IdleProjectionNotificationCannotStartANewClaimMidRepair()
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        vm.ImagesPage.PullReference = "example:latest";
        Assert.True(vm.TryBeginEventRefresh());
        var attempted = false;
        var admitted = false;
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName != nameof(vm.ImagesPage.CanPull) || vm.IsBusy) return;
            attempted = true;
            admitted = vm.TryBeginEventRefresh();
        };
        vm.ImagesPage.PropertyChanging += before;
        vm.EndEventRefresh();
        vm.ImagesPage.PropertyChanging -= before;

        Assert.True(attempted);
        Assert.False(admitted);
        Assert.False(AccessBusy(vm));
        Assert.True(vm.ImagesPage.CanPull);
        Assert.True(vm.TryBeginEventRefresh());
        Assert.False(vm.ImagesPage.CanPull);
        vm.EndEventRefresh();
    }

    [Fact]
    public void IdleProjectionFailureDoesNotLeaveRepairGateClosed()
    {
        using var vm = new MainViewModel(new FakeWslcClient());
        vm.ImagesPage.PullReference = "example:latest";
        Assert.True(vm.TryBeginEventRefresh());
        var failure = new InvalidOperationException("projection notification");
        PropertyChangingEventHandler before = (_, e) =>
        {
            if (e.PropertyName == nameof(vm.ImagesPage.CanPull) && !vm.IsBusy) throw failure;
        };
        vm.ImagesPage.PropertyChanging += before;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => vm.EndEventRefresh()));
        vm.ImagesPage.PropertyChanging -= before;

        Assert.False(AccessBusy(vm));
        Assert.True(vm.TryBeginEventRefresh());
        vm.EndEventRefresh();
        Assert.True(vm.ImagesPage.CanPull);
    }
}
