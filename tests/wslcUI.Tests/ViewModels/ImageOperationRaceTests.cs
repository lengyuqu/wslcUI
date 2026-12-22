using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class ImageOperationRaceTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ThrowingBusyObserverCannotLeakClaimOrSkipOtherObservers(bool useBuild, bool throwOnBusy)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var images = new ImagesViewModel(resources, client, null);
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        var vm = useBuild ? (object)build : images;
        var field = vm.GetType().GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CancellationTokenSource? operation = null;
        var failures = 0;
        EventHandler<bool> throwing = (_, busy) =>
        {
            if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
            if (busy == throwOnBusy) { failures++; throw new InvalidOperationException("observer"); }
        };
        EventHandler<bool> shell = (_, busy) => resources.IsBusy = busy;
        if (useBuild) { build.BusyChanged += throwing; build.BusyChanged += shell; }
        else { images.BusyChanged += throwing; images.BusyChanged += shell; }
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PullCommand.ExecuteAsync(null);

        await Record.ExceptionAsync(run);
        Assert.Equal(1, failures);
        Assert.Equal(throwOnBusy ? 0 : 1, calls);
        Assert.False(resources.IsBusy);
        Assert.False(images.IsWorking);
        Assert.False(build.IsBuilding);
        Assert.Null(field.GetValue(vm));
        Assert.NotNull(operation);
        Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());

        if (useBuild) build.BusyChanged -= throwing;
        else images.BusyChanged -= throwing;
        await run();
        Assert.Equal(throwOnBusy ? 1 : 2, calls);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task ThrowingBusyPropertyNotificationReleasesClaim(bool useBuild, bool changing, bool onStart)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var images = new ImagesViewModel(resources, client, null);
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        var vm = useBuild ? (object)build : images;
        var propertyName = useBuild ? nameof(BuildViewModel.IsBuilding) : nameof(ImagesViewModel.IsWorking);
        var field = vm.GetType().GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CancellationTokenSource? operation = null;
        EventHandler<bool> shell = (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
        };
        if (useBuild) build.BusyChanged += shell;
        else images.BusyChanged += shell;
        var changingSource = (INotifyPropertyChanging)vm;
        var changedSource = (INotifyPropertyChanged)vm;
        var triggered = false;
        bool IsActive() => useBuild ? build.IsBuilding : images.IsWorking;
        PropertyChangingEventHandler before = (_, args) =>
        {
            if (!triggered && args.PropertyName == propertyName && IsActive() == !onStart)
            { triggered = true; throw new InvalidOperationException("changing"); }
        };
        PropertyChangedEventHandler after = (_, args) =>
        {
            if (!triggered && args.PropertyName == propertyName && IsActive() == onStart)
            { triggered = true; throw new InvalidOperationException("changed"); }
        };
        if (changing) changingSource.PropertyChanging += before;
        else changedSource.PropertyChanged += after;
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PullCommand.ExecuteAsync(null);

        await Record.ExceptionAsync(run);
        Assert.True(triggered);
        Assert.Equal(onStart ? 0 : 1, calls);
        Assert.False(resources.IsBusy);
        Assert.False(IsActive());
        Assert.Null(field.GetValue(vm));
        Assert.NotNull(operation);
        Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());
        Assert.True(useBuild ? build.CanBuild : images.CanPull);

        if (changing) changingSource.PropertyChanging -= before;
        else changedSource.PropertyChanged -= after;
        await run();
        Assert.Equal(onStart ? 1 : 2, calls);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TeardownNotificationsCannotSynchronouslyReenterSamePage(bool useBuild)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var images = new ImagesViewModel(resources, client, null);
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PullCommand.ExecuteAsync(null);
        Task? onChanging = null;
        Task? onRelease = null;
        EventHandler<bool> shell = (_, busy) =>
        {
            resources.IsBusy = busy;
            if (!busy && onRelease is null) onRelease = run();
        };
        PropertyChangingEventHandler changing = (_, args) =>
        {
            if (args.PropertyName == (useBuild ? nameof(BuildViewModel.IsBuilding) : nameof(ImagesViewModel.IsWorking)) &&
                (useBuild ? build.IsBuilding : images.IsWorking) && onChanging is null)
                onChanging = run();
        };
        if (useBuild) { build.BusyChanged += shell; build.PropertyChanging += changing; }
        else { images.BusyChanged += shell; images.PropertyChanging += changing; }

        await run();
        Assert.NotNull(onChanging);
        Assert.NotNull(onRelease);
        await onChanging!;
        await onRelease!;
        Assert.Equal(1, calls);
        Assert.False(resources.IsBusy);
        if (useBuild) { build.BusyChanged -= shell; build.PropertyChanging -= changing; }
        else { images.BusyChanged -= shell; images.PropertyChanging -= changing; }
        await run();
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThrowingInitialStatusAndErrorObserversStillReleaseClaim(bool useBuild)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var images = new ImagesViewModel(resources, client, null);
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        EventHandler<bool> shell = (_, busy) => resources.IsBusy = busy;
        var statusCalled = false;
        var errorCalled = false;
        EventHandler<string> status = (_, _) => { statusCalled = true; throw new InvalidOperationException("status"); };
        EventHandler<Exception> error = (_, _) => { errorCalled = true; throw new InvalidOperationException("error"); };
        if (useBuild) { build.BusyChanged += shell; build.StatusRequested += status; build.ErrorRaised += error; }
        else { images.BusyChanged += shell; images.StatusRequested += status; images.ErrorRaised += error; }
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PullCommand.ExecuteAsync(null);

        var thrown = await Record.ExceptionAsync(run);
        if (useBuild) Assert.Null(thrown); else Assert.NotNull(thrown);
        Assert.True(statusCalled);
        Assert.True(errorCalled);
        Assert.Equal(0, calls);
        Assert.False(resources.IsBusy);
        Assert.False(useBuild ? build.IsBuilding : images.IsWorking);
        if (useBuild) { build.StatusRequested -= status; build.ErrorRaised -= error; }
        else { images.StatusRequested -= status; images.ErrorRaised -= error; }
        await run();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Pull_InitialStatusAndErrorFailuresPreserveBothExceptions()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var logged = new List<Exception>();
        var errors = new List<Exception>();
        var statusFailure = new InvalidOperationException("initial status");
        var notificationFailure = new InvalidOperationException("error observer");
        var vm = new ImagesViewModel(resources, client, null, logged.Add);
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, _) => throw statusFailure;
        vm.ErrorRaised += (_, _) => throw notificationFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);

        var thrown = await Record.ExceptionAsync(() => vm.PullCommand.ExecuteAsync(null));

        Assert.Same(notificationFailure, thrown);
        Assert.Contains(errors, error => ReferenceEquals(error, statusFailure));
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, notificationFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, notificationFailure));
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Pull_InitialStatusFailureIsHandledWhenErrorObserverSucceeds()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var logged = new List<Exception>();
        var errors = new List<Exception>();
        var statusFailure = new InvalidOperationException("initial status");
        var vm = new ImagesViewModel(resources, client, null, logged.Add);
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, _) => throw statusFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);

        Assert.Null(await Record.ExceptionAsync(() => vm.PullCommand.ExecuteAsync(null)));

        Assert.Same(statusFailure, Assert.Single(errors));
        Assert.Empty(logged);
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThrowingOutputInitializationReleasesBuildOrPush(bool useBuild)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image } };
        var images = new ImagesViewModel(resources, client, null) { SelectedItem = image, PushOutput = "old" };
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1", BuildOutput = "old" };
        EventHandler<bool> shell = (_, busy) => resources.IsBusy = busy;
        if (useBuild) build.BusyChanged += shell; else images.BusyChanged += shell;
        var vm = useBuild ? (INotifyPropertyChanging)build : images;
        var propertyName = useBuild ? nameof(BuildViewModel.BuildOutput) : nameof(ImagesViewModel.PushOutput);
        var triggered = false;
        PropertyChangingEventHandler throwing = (_, args) =>
        {
            if (args.PropertyName == propertyName) { triggered = true; throw new InvalidOperationException("output"); }
        };
        vm.PropertyChanging += throwing;
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PushImageCommand.ExecuteAsync(null);

        await Record.ExceptionAsync(run);
        Assert.True(triggered);
        Assert.Equal(0, calls);
        Assert.False(resources.IsBusy);
        Assert.False(useBuild ? build.IsBuilding : images.IsWorking);
        vm.PropertyChanging -= throwing;
        await run();
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThrowingFinalProgressDeliveryCannotPreventCleanup(bool useBuild)
    {
        var previousContext = SynchronizationContext.Current;
        var context = new QueuedContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var (client, proxy) = MakeClient();
            var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
            var resources = new Resources { ImageItems = new[] { image } };
            var images = new ImagesViewModel(resources, client, null) { SelectedItem = image };
            var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
            EventHandler<bool> shell = (_, busy) => resources.IsBusy = busy;
            EventHandler<Exception> error = (_, _) => throw new InvalidOperationException("error observer");
            if (useBuild) { build.BusyChanged += shell; build.ErrorRaised += error; }
            else { images.BusyChanged += shell; images.ErrorRaised += error; }
            var active = false;
            var outputThrows = 0;
            var vm = useBuild ? (INotifyPropertyChanging)build : images;
            var propertyName = useBuild ? nameof(BuildViewModel.BuildOutput) : nameof(ImagesViewModel.PushOutput);
            PropertyChangingEventHandler output = (_, args) =>
            {
                if (active && args.PropertyName == propertyName) { outputThrows++; throw new InvalidOperationException("progress observer"); }
            };
            vm.PropertyChanging += output;
            proxy.Handler = (_, args) =>
            {
                ((IProgress<string>)args![useBuild ? 2 : 3]!).Report("pending output");
                active = true;
                return Task.FromException(new InvalidOperationException("backend"));
            };
            Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PushImageCommand.ExecuteAsync(null);

            Assert.Null(await Record.ExceptionAsync(run));
            Assert.True(outputThrows >= (useBuild ? 1 : 2));
            Assert.False(resources.IsBusy);
            Assert.False(useBuild ? build.IsBuilding : images.IsWorking);
            context.Drain();
            vm.PropertyChanging -= output;
            if (useBuild) build.ErrorRaised -= error; else images.ErrorRaised -= error;
            var calls = 0;
            proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
            await run();
            Assert.Equal(1, calls);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    [Theory]
    [InlineData(true, "success")]
    [InlineData(true, "refresh-failure")]
    [InlineData(true, "failure")]
    [InlineData(true, "cancel")]
    [InlineData(false, "success")]
    [InlineData(false, "failure")]
    [InlineData(false, "cancel")]
    public async Task AsynchronouslyDispatchedProgressFailurePreservesOutcomeAndCleanup(bool useBuild, string result)
    {
        var context = new PumpedContext();
        var logged = new ConcurrentQueue<Exception>();
        var (client, proxy) = MakeClient();
        var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image }, FailImageRefresh = result == "refresh-failure" };
        var build = new BuildViewModel(client, resources, logged.Enqueue) { BuildContext = "context", BuildTag = "test:1" };
        var images = new ImagesViewModel(resources, client, null, logged.Enqueue) { SelectedItem = image };
        var observerFailure = new OperationCanceledException("progress observer");
        var notificationFailure = new InvalidOperationException("error notification observer");
        var backendFailure = new InvalidOperationException("backend failure");
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();
        var statuses = new List<string>();
        var successes = 0;
        var isProgress = false;
        var observedContext = true;
        CancellationToken token = default;
        EventHandler<bool> shell = (_, busy) => resources.IsBusy = busy;
        EventHandler<Exception> brokenErrorObserver = (_, _) => throw notificationFailure;
        EventHandler<Exception> laterErrorObserver = (_, error) =>
        {
            observedContext &= ReferenceEquals(SynchronizationContext.Current, context);
            errors.Add(error);
        };
        EventHandler<string> status = (_, text) => statuses.Add(text);
        EventHandler succeeded = (_, _) => successes++;
        if (useBuild)
        {
            build.BusyChanged += shell;
            build.ErrorRaised += brokenErrorObserver;
            build.ErrorRaised += laterErrorObserver;
            build.StatusRequested += status;
            build.Succeeded += succeeded;
        }
        else
        {
            images.BusyChanged += shell;
            images.ErrorRaised += brokenErrorObserver;
            images.ErrorRaised += laterErrorObserver;
            images.StatusRequested += status;
            images.Succeeded += succeeded;
        }
        var source = useBuild ? (INotifyPropertyChanging)build : images;
        var outputName = useBuild ? nameof(BuildViewModel.BuildOutput) : nameof(ImagesViewModel.PushOutput);
        PropertyChangingEventHandler output = (_, args) =>
        {
            if (isProgress && args.PropertyName == outputName)
            {
                observedContext &= ReferenceEquals(SynchronizationContext.Current, context);
                throw observerFailure;
            }
        };
        source.PropertyChanging += output;
        proxy.Handler = (_, args) =>
        {
            token = (CancellationToken)args![useBuild ? 3 : 4]!;
            ((IProgress<string>)args[useBuild ? 2 : 3]!).Report("pending output");
            isProgress = true;
            return backend.Task;
        };
        Func<Task> run = () => useBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PushImageCommand.ExecuteAsync(null);

        var operation = context.Run(run);
        // The drain runs while the backend is still pending, not during Complete.
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.False(operation.IsCompleted);
        Assert.True(resources.IsBusy);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.Contains(logged, item => ReferenceEquals(item, observerFailure));

        if (result == "cancel")
        {
            context.Run(() => { if (useBuild) build.CancelBuildCommand.Execute(null); else images.CancelWorkCommand.Execute(null); });
            Assert.True(token.IsCancellationRequested);
            backend.SetCanceled(token);
        }
        else if (result == "failure") backend.SetException(backendFailure);
        else backend.SetResult();

        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.Null(await Record.ExceptionAsync(() => operation.WaitAsync(TimeSpan.FromSeconds(5))));
        var diagnostic = Assert.Single(errors, item => ReferenceEquals(item.InnerException, observerFailure));
        Assert.IsType<InvalidOperationException>(diagnostic);
        Assert.Contains(logged, item => ReferenceEquals(item, notificationFailure));
        Assert.True(observedContext);
        Assert.False(resources.IsBusy);
        Assert.False(useBuild ? build.IsBuilding : images.IsWorking);
        Assert.Equal(useBuild ? 1 : 0, resources.ImageRefreshes);
        Assert.Equal(result == "success" || result == "refresh-failure" ? 1 : 0, successes);
        if (result == "failure")
        {
            Assert.Contains(errors, item => ReferenceEquals(item, backendFailure));
            Assert.Contains("backend failure", diagnostic.Message);
        }
        else if (result == "cancel")
        {
            Assert.Contains("取消", diagnostic.Message);
            Assert.Contains(statuses, text => text.Contains("已取消"));
        }
        else if (result == "refresh-failure")
        {
            Assert.Contains(errors, item => item.InnerException?.Message == "refresh");
            Assert.Contains("刷新失败", diagnostic.Message);
        }
        else Assert.Contains(useBuild ? "构建完成" : "已推送", diagnostic.Message);

        source.PropertyChanging -= output;
        var retryCalls = 0;
        resources.FailImageRefresh = false;
        proxy.Handler = (_, _) => { retryCalls++; return Task.CompletedTask; };
        await run();
        Assert.Equal(1, retryCalls);
    }

    [Fact]
    public async Task ProgressBufferRetainsFirstAndLogsEveryDispatchedFailure()
    {
        var context = new PumpedContext();
        var logged = new ConcurrentQueue<Exception>();
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");
        var calls = 0;
        var progress = context.Run(() => new BufferedLineProgress(_ =>
        {
            calls++;
            throw calls == 1 ? first : second;
        }, logged.Enqueue));
        progress.Report("one");
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        progress.Report("two");
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.Same(first, Record.Exception(progress.Complete));
        Assert.Null(Record.Exception(progress.Complete));
        Assert.Equal(new Exception[] { first, second }, logged.ToArray());
    }

    [Theory]
    [InlineData("success")]
    [InlineData("status")]
    [InlineData("working")]
    [InlineData("busy")]
    public async Task PushCompletionObserverFailuresAreReportedAfterCleanup(string failurePoint)
    {
        var logged = new ConcurrentQueue<Exception>();
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image } };
        var vm = new ImagesViewModel(resources, client, null, logged.Enqueue) { SelectedItem = image };
        var expected = new InvalidOperationException(failurePoint);
        var notificationFailure = new InvalidOperationException("notification");
        var errors = new List<Exception>();
        var successes = 0;
        var inject = true;
        CancellationTokenSource? operation = null;
        var field = typeof(ImagesViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        vm.BusyChanged += (_, busy) =>
        {
            if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
            if (inject && !busy && failurePoint == "busy") throw expected;
        };
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.PropertyChanging += (_, args) =>
        {
            if (inject && vm.IsWorking && args.PropertyName == nameof(ImagesViewModel.IsWorking) && failurePoint == "working")
                throw expected;
        };
        vm.StatusRequested += (_, text) =>
        {
            if (inject && text.StartsWith("已推送", StringComparison.Ordinal) && failurePoint == "status") throw expected;
        };
        vm.Succeeded += (_, _) => { if (inject && failurePoint == "success") throw expected; };
        vm.Succeeded += (_, _) => successes++;
        vm.ErrorRaised += (_, _) => throw notificationFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);

        Assert.Null(await Record.ExceptionAsync(() => vm.PushImageCommand.ExecuteAsync(null)));
        var diagnostic = Assert.Single(errors, error => ReferenceEquals(error.InnerException, expected));
        Assert.Contains("已推送", diagnostic.Message);
        Assert.Contains(logged, error => ReferenceEquals(error, expected));
        Assert.Contains(logged, error => ReferenceEquals(error, notificationFailure));
        Assert.Equal(1, calls);
        Assert.Equal(1, successes);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.Null(field.GetValue(vm));
        Assert.NotNull(operation);
        Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());

        inject = false;
        await vm.PushImageCommand.ExecuteAsync(null);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Build_PropertyChangingCannotSynchronouslyReenter()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return pending.Task; };
        var vm = new BuildViewModel(client, new Resources()) { BuildContext = "context", BuildTag = "test:1" };
        Task? nested = null;
        vm.PropertyChanging += (_, args) =>
        {
            if (args.PropertyName == nameof(BuildViewModel.IsBuilding) && nested is null)
                nested = vm.BuildImageCommand.ExecuteAsync(null);
        };

        var operation = vm.BuildImageCommand.ExecuteAsync(null);
        Assert.NotNull(nested);
        await nested;
        Assert.Equal(1, calls);
        pending.SetResult();
        await operation;
    }

    [Fact]
    public async Task Pull_PropertyChangingCannotSynchronouslyReenter()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return pending.Task; };
        var vm = new ImagesViewModel(new Resources(), client, null);
        Task? nested = null;
        vm.PropertyChanging += (_, args) =>
        {
            if (args.PropertyName == nameof(ImagesViewModel.IsWorking) && nested is null)
                nested = vm.PullCommand.ExecuteAsync(null);
        };

        var operation = vm.PullCommand.ExecuteAsync(null);
        Assert.NotNull(nested);
        await nested;
        Assert.Equal(1, calls);
        pending.SetResult();
        await operation;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PropertyChangingCannotStartOperationOnAnotherPage(bool startBuild)
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return pending.Task; };
        var resources = new Resources();
        var images = new ImagesViewModel(resources, client, null);
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        images.BusyChanged += (_, busy) => resources.IsBusy = busy;
        build.BusyChanged += (_, busy) => resources.IsBusy = busy;
        Task? nested = null;
        if (startBuild)
            build.PropertyChanging += (_, args) =>
            {
                if (args.PropertyName == nameof(BuildViewModel.IsBuilding) && nested is null)
                    nested = images.PullCommand.ExecuteAsync(null);
            };
        else
            images.PropertyChanging += (_, args) =>
            {
                if (args.PropertyName == nameof(ImagesViewModel.IsWorking) && nested is null)
                    nested = build.BuildImageCommand.ExecuteAsync(null);
            };

        var operation = startBuild ? build.BuildImageCommand.ExecuteAsync(null) : images.PullCommand.ExecuteAsync(null);
        Assert.NotNull(nested);
        await nested;
        Assert.Equal(1, calls);
        pending.SetResult();
        await operation;
        Assert.False(resources.IsBusy);
    }

    [Fact]
    public async Task ResourceBusyBlocksAllExecutionEvenBeforeGlobalBusyPropagation()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var image = new ImageInfo { Repository = "app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image }, IsBusy = true };
        var dialog = new Dialog();
        var images = new ImagesViewModel(resources, client, dialog) { SelectedItem = image, TagTarget = "app:2" };
        images.SetSelection(new[] { image.Reference });
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };

        await images.PullCommand.ExecuteAsync(null);
        await images.DeleteImageCommand.ExecuteAsync(null);
        await images.BatchDeleteImagesCommand.ExecuteAsync(null);
        await images.RegistryLoginCommand.ExecuteAsync(null);
        await images.RegistryLogoutCommand.ExecuteAsync(null);
        await images.PushImageCommand.ExecuteAsync(null);
        await images.TagImageCommand.ExecuteAsync(null);
        await build.BuildImageCommand.ExecuteAsync(null);
        Assert.Equal(0, calls);
        Assert.Equal(0, dialog.ConfirmCalls);
        Assert.False(images.IsWorking);
        Assert.False(build.IsBuilding);
    }

    [Fact]
    public async Task Build_GatesReentryAndKeepsCancelAvailableDuringGlobalBusy()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, proxy) = MakeClient();
        var calls = 0;
        CancellationToken token = default;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.BuildImageAsync), method.Name);
            calls++;
            token = (CancellationToken)args![3]!;
            return pending.Task;
        };
        var resources = new Resources();
        var vm = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        vm.BusyChanged += (_, busy) => vm.SetGlobalBusy(busy);

        vm.SetGlobalBusy(true);
        await vm.BuildImageCommand.ExecuteAsync(null);
        Assert.Equal(0, calls);
        vm.SetGlobalBusy(false);

        var operation = vm.BuildImageCommand.ExecuteAsync(null);
        Assert.True(vm.IsBuilding);
        Assert.True(vm.CanCancel);
        await vm.BuildImageCommand.ExecuteAsync(null);
        Assert.Equal(1, calls);
        vm.CancelBuildCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        Assert.True(vm.IsBuilding);
        Assert.False(vm.CanCancel);
        pending.SetCanceled(token);
        await operation;
        Assert.False(vm.IsBuilding);
        Assert.Equal(1, resources.ImageRefreshes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_SuccessRefreshesAndDistinguishesRefreshFailure(bool failRefresh)
    {
        var (client, proxy) = MakeClient();
        proxy.Handler = (_, _) => Task.CompletedTask;
        var resources = new Resources { FailImageRefresh = failRefresh };
        var vm = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
        var statuses = new List<string>();
        var errors = new List<Exception>();
        vm.StatusRequested += (_, text) => statuses.Add(text);
        vm.ErrorRaised += (_, error) => errors.Add(error);

        await vm.BuildImageCommand.ExecuteAsync(null);

        Assert.Equal(1, resources.ImageRefreshes);
        Assert.False(vm.IsBuilding);
        if (failRefresh)
        {
            Assert.Contains("构建已成功", Assert.Single(errors).Message);
            Assert.Contains("刷新失败", statuses[^1]);
        }
        else
        {
            Assert.Empty(errors);
            Assert.Contains("构建完成", statuses[^1]);
        }
    }

    [Fact]
    public async Task Delete_ClaimsBusyBeforeConfirmationAndRevalidatesSelection()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { a, b } };
        var dialog = new Dialog();
        var vm = new ImagesViewModel(resources, client, dialog) { SelectedItem = a };
        vm.BusyChanged += (_, busy) => vm.SetGlobalBusy(busy);

        var operation = vm.DeleteImageCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        Assert.Equal(1, dialog.ConfirmCalls);
        await vm.DeleteImageCommand.ExecuteAsync(null);
        Assert.Equal(1, dialog.ConfirmCalls);
        vm.SelectedItem = b;
        dialog.Confirmation.SetResult(true);
        await operation;
        Assert.Equal(0, calls);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData("progress", false, false)]
    [InlineData("progress", true, false)]
    [InlineData("progress-changed", true, false)]
    [InlineData("progress-status", true, false)]
    [InlineData("success", false, false)]
    [InlineData("success", true, false)]
    [InlineData("status", false, false)]
    [InlineData("status", true, false)]
    [InlineData("refresh-error", true, false)]
    [InlineData("success", true, true)]
    public async Task Build_CompletionObserverFailureStillRefreshesAndPreservesOutcome(
        string failurePoint, bool failRefresh, bool cancelBeforeSuccess)
    {
        var previousContext = SynchronizationContext.Current;
        var context = new QueuedContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var (client, proxy) = MakeClient();
            var resources = new Resources { FailImageRefresh = failRefresh };
            var vm = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "test:1" };
            var field = typeof(BuildViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
            CancellationTokenSource? operation = null;
            vm.BusyChanged += (_, busy) =>
            {
                resources.IsBusy = busy;
                if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
            };
            Exception expected = cancelBeforeSuccess
                ? new OperationCanceledException("observer")
                : new InvalidOperationException("observer");
            var fired = false;
            var active = false;
            var inject = true;
            var calls = 0;
            proxy.Handler = (method, args) =>
            {
                Assert.Equal(nameof(IWslcClient.BuildImageAsync), method.Name);
                calls++;
                if (failurePoint.StartsWith("progress", StringComparison.Ordinal))
                    ((IProgress<string>)args![2]!).Report("pending output");
                if (inject && cancelBeforeSuccess) vm.CancelBuildCommand.Execute(null);
                active = true;
                return Task.CompletedTask;
            };
            vm.PropertyChanging += (_, args) =>
            {
                if (inject && failurePoint == "progress" && active && args.PropertyName == nameof(BuildViewModel.BuildOutput))
                {
                    fired = true;
                    throw expected;
                }
            };
            vm.PropertyChanged += (_, args) =>
            {
                if (inject && failurePoint == "progress-changed" && active && args.PropertyName == nameof(BuildViewModel.BuildOutput))
                { fired = true; throw expected; }
            };
            vm.Succeeded += (_, _) =>
            {
                if (inject && failurePoint == "success") { fired = true; throw expected; }
            };
            var successes = 0;
            vm.Succeeded += (_, _) => successes++;
            vm.StatusRequested += (_, status) =>
            {
                if (inject && failurePoint == "status" && status.StartsWith("镜像 ", StringComparison.Ordinal))
                {
                    fired = true;
                    throw expected;
                }
                if (inject && failurePoint == "progress-status" && status.StartsWith("构建 test:1:", StringComparison.Ordinal))
                { fired = true; throw expected; }
            };
            var statuses = new List<string>();
            var errors = new List<Exception>();
            vm.StatusRequested += (_, status) => statuses.Add(status);
            vm.ErrorRaised += (_, _) =>
            {
                if (inject && failurePoint == "refresh-error") { fired = true; throw expected; }
                if (inject && failurePoint == "progress" && failRefresh) throw new InvalidOperationException("later observer");
            };
            vm.ErrorRaised += (_, error) => errors.Add(error);

            var thrown = await Record.ExceptionAsync(() => vm.BuildImageCommand.ExecuteAsync(null));

            Assert.Null(thrown);
            Assert.True(fired);
            Assert.Equal(1, calls);
            Assert.Equal(1, resources.ImageRefreshes);
            Assert.Equal(1, successes); // A throwing earlier subscriber cannot hide success from the shell.
            Assert.Contains(statuses, status => status.Contains("构建完成"));
            Assert.DoesNotContain(statuses, status => status == "构建已取消");
            if (failRefresh)
            {
                Assert.Contains("刷新失败", statuses[^1]);
                var error = Assert.Single(errors, item => item.InnerException?.Message == "refresh");
                Assert.Contains("构建已成功", error.Message);
                Assert.Equal("refresh", error.InnerException?.Message);
            }
            var observerError = Assert.Single(errors, item => ReferenceEquals(item.InnerException, expected));
            Assert.IsType<InvalidOperationException>(observerError);
            Assert.Contains("界面通知发生异常", observerError.Message);
            Assert.Equal(failRefresh ? 2 : 1, errors.Count);
            Assert.False(vm.IsBuilding);
            Assert.False(resources.IsBusy);
            Assert.Null(field.GetValue(vm));
            Assert.NotNull(operation);
            Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());
            context.Drain(); // The queued progress callback must not deliver after completion.
            inject = false;
            resources.FailImageRefresh = false;
            await vm.BuildImageCommand.ExecuteAsync(null);
            Assert.Equal(2, calls);
            Assert.Equal(2, resources.ImageRefreshes);
            Assert.False(vm.IsBuilding);
            Assert.False(resources.IsBusy);
            context.Drain();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    [Theory]
    [InlineData("delete", "selection-changing", false, false)]
    [InlineData("delete", "selection-changing", true, false)]
    [InlineData("delete", "selection-changed", true, false)]
    [InlineData("delete", "status", false, false)]
    [InlineData("delete", "status", true, false)]
    [InlineData("delete", "success", true, false)]
    [InlineData("delete", "warning", true, false)]
    [InlineData("tag", "status", false, false)]
    [InlineData("tag", "status", true, false)]
    [InlineData("tag", "success", true, false)]
    [InlineData("tag", "warning", true, false)]
    [InlineData("tag", "success", true, true)]
    public async Task SingleMutation_CompletionObserverFailureStillRefreshesAndReportsWarning(
        string command, string failurePoint, bool failRefresh, bool cancelBeforeSuccess)
    {
        var (client, proxy) = MakeClient();
        var image = new ImageInfo { Repository = "app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image }, FailImageRefresh = failRefresh };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var field = typeof(ImagesViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CancellationTokenSource? operation = null;
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
        };
        Exception expected = cancelBeforeSuccess
            ? new OperationCanceledException("observer")
            : new InvalidOperationException("observer");
        var fired = false;
        var inject = true;
        var calls = 0;
        proxy.Handler = (method, _) =>
        {
            Assert.Equal(command == "delete" ? nameof(IWslcClient.DeleteImageAsync) : nameof(IWslcClient.TagImageAsync), method.Name);
            calls++;
            if (inject && cancelBeforeSuccess) vm.CancelWorkCommand.Execute(null);
            return Task.CompletedTask;
        };
        vm.PropertyChanging += (_, args) =>
        {
            if (!fired && failurePoint == "selection-changing" && args.PropertyName == nameof(vm.SelectedItem))
            { fired = true; throw expected; }
        };
        vm.PropertyChanged += (_, args) =>
        {
            if (!fired && failurePoint == "selection-changed" && args.PropertyName == nameof(vm.SelectedItem))
            { fired = true; throw expected; }
        };
        vm.StatusRequested += (_, status) =>
        {
            if (!fired && failurePoint == "status" && (status.Contains("已删除") || status.Contains("已打标签")))
            { fired = true; throw expected; }
            // A later observer failure must not replace the earlier selection failure.
            if (inject && fired && failurePoint == "selection-changing" && status.Contains("已删除"))
                throw new InvalidOperationException("later observer");
        };
        vm.Succeeded += (_, _) =>
        {
            if (inject && failurePoint == "success") { fired = true; throw expected; }
        };
        vm.NotifyRequested += (_, _) =>
        {
            if (inject && failurePoint == "warning") { fired = true; throw expected; }
        };
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var signals = new List<string>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { signals.Add("warning"); warnings.Add(warning); };

        var thrown = await Record.ExceptionAsync(() => command == "delete"
            ? vm.DeleteImageCommand.ExecuteAsync(null) : vm.TagImageCommand.ExecuteAsync(null));

        Assert.Same(expected, thrown);
        Assert.True(fired);
        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.DoesNotContain(statuses, status => status == "删除已取消" || status == "打标签已取消");
        if (failRefresh)
        {
            Assert.Equal(new[] { "success", "warning" }, signals);
            var warning = Assert.Single(warnings);
            Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
            Assert.Contains(command == "delete" ? "已删除" : "已打标签", warning.Message);
            Assert.Contains("刷新失败：refresh", warning.Message);
        }
        else
        {
            Assert.Equal(new[] { "success" }, signals);
            Assert.Empty(warnings);
        }
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.Null(field.GetValue(vm));
        Assert.NotNull(operation);
        Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());
        inject = false;
        resources.FailImageRefresh = false;
        vm.SelectedItem = image;
        await (command == "delete" ? vm.DeleteImageCommand.ExecuteAsync(null) : vm.TagImageCommand.ExecuteAsync(null));
        Assert.Equal(2, calls);
        Assert.Equal(2, resources.ImageRefreshes);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData("selection", false)]
    [InlineData("selection", true)]
    [InlineData("selection-changed", true)]
    [InlineData("references", true)]
    [InlineData("references-changed", true)]
    [InlineData("status", false)]
    [InlineData("status", true)]
    [InlineData("success", true)]
    [InlineData("warning", true)]
    public async Task BatchDelete_CompletionObserverFailurePreservesRefreshAndPartialResults(string failurePoint, bool failRefresh)
    {
        var (client, proxy) = MakeClient();
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { a, b }, FailImageRefresh = failRefresh };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = a };
        vm.SetSelection(new[] { a.Reference, b.Reference });
        var field = typeof(ImagesViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CancellationTokenSource? operation = null;
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy) operation = (CancellationTokenSource?)field.GetValue(vm);
        };
        var expected = new InvalidOperationException("observer");
        var fired = false;
        var inject = true;
        var calls = 0;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            calls++;
            return (string)args![0]! == b.Reference
                ? Task.FromException(new InvalidOperationException("delete rejected")) : Task.CompletedTask;
        };
        vm.PropertyChanging += (_, args) =>
        {
            if (!fired && ((failurePoint == "selection" && args.PropertyName == nameof(vm.SelectedItem)) ||
                           (failurePoint == "references" && args.PropertyName == nameof(vm.SelectedReferences))))
            { fired = true; throw expected; }
        };
        vm.PropertyChanged += (_, args) =>
        {
            if (!fired && ((failurePoint == "selection-changed" && args.PropertyName == nameof(vm.SelectedItem)) ||
                           (failurePoint == "references-changed" && args.PropertyName == nameof(vm.SelectedReferences))))
            { fired = true; throw expected; }
        };
        vm.StatusRequested += (_, status) =>
        {
            if (inject && failurePoint == "status" && status.Contains("已删除")) { fired = true; throw expected; }
        };
        vm.Succeeded += (_, _) =>
        {
            if (inject && failurePoint == "success") { fired = true; throw expected; }
        };
        vm.NotifyRequested += (_, _) =>
        {
            if (inject && failurePoint == "warning") { fired = true; throw expected; }
        };
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var signals = new List<string>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { signals.Add("warning"); warnings.Add(warning); };

        var thrown = await Record.ExceptionAsync(() => vm.BatchDeleteImagesCommand.ExecuteAsync(null));

        Assert.Same(expected, thrown);
        Assert.True(fired);
        Assert.Equal(2, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.Equal(new[] { "success", "warning" }, signals);
        Assert.Contains("已删除 1 个，1 个失败", statuses[^1]);
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.Contains($"{b.Reference}：delete rejected", warning.Message);
        if (failRefresh) Assert.Contains("刷新失败：refresh", warning.Message);
        else Assert.DoesNotContain("刷新失败", warning.Message);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.Null(field.GetValue(vm));
        Assert.NotNull(operation);
        Assert.Throws<ObjectDisposedException>(() => operation!.Cancel());
        inject = false;
        resources.FailImageRefresh = false;
        vm.SelectedItem = a;
        vm.SetSelection(new[] { a.Reference, b.Reference });
        await vm.BatchDeleteImagesCommand.ExecuteAsync(null);
        Assert.Equal(4, calls);
        Assert.Equal(2, resources.ImageRefreshes);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
    }

    [Fact]
    public async Task BatchDelete_SelectionObserverFailureAfterPartialCancellationStillRefreshes()
    {
        var (client, proxy) = MakeClient();
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var c = new ImageInfo { Repository = "c", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { a, b, c }, FailImageRefresh = true };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = a };
        vm.SetSelection(new[] { a.Reference, b.Reference, c.Reference });
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        var expected = new InvalidOperationException("selection observer");
        var fired = false;
        vm.PropertyChanging += (_, args) =>
        {
            if (!fired && args.PropertyName == nameof(vm.SelectedItem)) { fired = true; throw expected; }
        };
        var calls = 0;
        proxy.Handler = (_, args) =>
        {
            if (++calls == 1) return Task.CompletedTask;
            vm.CancelWorkCommand.Execute(null);
            return Task.FromCanceled((CancellationToken)args![1]!);
        };
        var statuses = new List<string>();
        var signals = new List<string>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var errors = new List<Exception>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { signals.Add("warning"); warnings.Add(warning); };
        vm.ErrorRaised += (_, error) => errors.Add(error);

        var thrown = await Record.ExceptionAsync(() => vm.BatchDeleteImagesCommand.ExecuteAsync(null));

        Assert.Same(expected, thrown);
        Assert.True(fired);
        Assert.Equal(2, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.Equal(new[] { "success", "warning" }, signals);
        Assert.Contains("已删除 1 个，0 个失败，2 个取消或未处理", statuses[^1]);
        Assert.Contains("刷新失败：refresh", Assert.Single(warnings).Message);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.Null(typeof(ImagesViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm));
    }

    [Theory]
    [InlineData("delete", false, false)]
    [InlineData("delete", true, false)]
    [InlineData("delete", true, true)]
    [InlineData("tag", false, false)]
    [InlineData("tag", true, false)]
    [InlineData("tag", true, true)]
    public async Task SingleMutation_RefreshFailureIsWarningNotOperationFailure(
        string command, bool failRefresh, bool cancelBeforeSuccess)
    {
        var (client, proxy) = MakeClient();
        var image = new ImageInfo { Repository = "app", Tag = "1" };
        var resources = new Resources
        {
            ImageItems = new[] { image },
            FailImageRefresh = failRefresh && !cancelBeforeSuccess,
            ImageRefreshFailure = cancelBeforeSuccess ? new OperationCanceledException("refresh canceled") : null,
        };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var calls = 0;
        proxy.Handler = (method, args) =>
        {
            calls++;
            Assert.Equal(command == "delete" ? nameof(IWslcClient.DeleteImageAsync) : nameof(IWslcClient.TagImageAsync), method.Name);
            Assert.Equal(image.Reference, (string)args![0]!);
            if (command == "tag") Assert.Equal("app:2", (string)args![1]!);
            if (cancelBeforeSuccess) vm.CancelWorkCommand.Execute(null);
            return Task.CompletedTask;
        };
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var signals = new List<string>();
        vm.StatusRequested += (_, value) => statuses.Add(value);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { warnings.Add(warning); signals.Add("warning"); };

        if (command == "delete") await vm.DeleteImageCommand.ExecuteAsync(null);
        else await vm.TagImageCommand.ExecuteAsync(null);

        var completed = command == "delete" ? $"镜像 {image.Reference} 已删除" : "已打标签 app:2";
        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.False(vm.IsWorking);
        Assert.Contains(completed, statuses[^1]);
        if (failRefresh)
        {
            Assert.Equal(new[] { "success", "warning" }, signals);
            var warning = Assert.Single(warnings);
            Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
            Assert.Contains(completed, warning.Message);
            Assert.Contains("刷新失败", warning.Message);
            Assert.Contains(cancelBeforeSuccess ? "refresh canceled" : "refresh", warning.Message);
            Assert.Contains("手动刷新", warning.Message);
            Assert.Contains("刷新失败", statuses[^1]);
            Assert.DoesNotContain("已取消", statuses[^1]);
        }
        else
        {
            Assert.Equal(new[] { "success" }, signals);
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("tag")]
    public async Task SingleMutation_BackendFailureDoesNotReportSuccessAndRefreshes(string command)
    {
        var (client, proxy) = MakeClient();
        proxy.Handler = (_, _) => Task.FromException(new InvalidOperationException("backend rejected"));
        var image = new ImageInfo { Repository = "app", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { image } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var errors = new List<Exception>();
        var successes = 0;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;

        if (command == "delete") await vm.DeleteImageCommand.ExecuteAsync(null);
        else await vm.TagImageCommand.ExecuteAsync(null);

        Assert.Equal("backend rejected", Assert.Single(errors).Message);
        Assert.Equal(0, successes);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("batch")]
    [InlineData("push")]
    public async Task ConfirmationRejectsSameTagWithChangedImageId(string command)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var original = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var replacement = new ImageInfo { Repository = "app", Tag = "1", Id = "222222222222" };
        var resources = new Resources { ImageItems = new[] { original } };
        var dialog = new Dialog();
        var vm = new ImagesViewModel(resources, client, dialog) { SelectedItem = original };
        vm.SetSelection(new[] { original.Reference });
        var operation = command switch
        {
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "push" => vm.PushImageCommand.ExecuteAsync(null),
            _ => vm.DeleteImageCommand.ExecuteAsync(null)
        };
        resources.ImageItems = new[] { replacement };
        vm.SelectedItem = replacement;
        dialog.Confirmation.SetResult(true);
        await operation;
        Assert.Equal(0, calls);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Push_DeclinedConfirmationReleasesBusy()
    {
        var (client, proxy) = MakeClient();
        proxy.Handler = (_, _) => throw new InvalidOperationException("must not start");
        var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
        var dialog = new Dialog();
        var vm = new ImagesViewModel(new Resources { ImageItems = new[] { image } }, client, dialog) { SelectedItem = image };

        var operation = vm.PushImageCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        dialog.Confirmation.SetResult(false);
        await operation;
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Login_GatesOtherOperationsDuringPasswordAndRevalidatesUser()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var dialog = new Dialog();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var password = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new ImagesViewModel(new Resources(), client, dialog) { RegistryUser = "first" };
        vm.PromptPassword = () => { requested.SetResult(); return password.Task; };
        vm.BusyChanged += (_, busy) => vm.SetGlobalBusy(busy);

        var operation = vm.RegistryLoginCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        dialog.Confirmation.SetResult(true);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.RegistryLogoutCommand.ExecuteAsync(null);
        Assert.Equal(0, calls);
        vm.RegistryUser = "second";
        password.SetResult("test-password");
        await operation;
        Assert.Equal(0, calls);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Push_CancelWaitsForBackendAndIgnoresLateProgress()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<string>? captured = null;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.PushImageAsync), method.Name);
            captured = (IProgress<string>)args![3]!;
            started.SetResult();
            return pending.Task;
        };
        var image = new ImageInfo { Repository = "registry/app", Tag = "1" };
        var dialog = new Dialog();
        var vm = new ImagesViewModel(new Resources { ImageItems = new[] { image } }, client, dialog) { SelectedItem = image };
        var statuses = new List<string>();
        vm.StatusRequested += (_, value) => statuses.Add(value);

        var operation = vm.PushImageCommand.ExecuteAsync(null);
        dialog.Confirmation.SetResult(true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelWorkCommand.Execute(null);
        Assert.True(vm.IsWorking);
        pending.SetResult();
        await operation;
        var output = vm.PushOutput;
        captured!.Report("late");
        Assert.Equal(output, vm.PushOutput);
        Assert.Contains("取消未生效", statuses[^1]);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task BatchDelete_CancelAfterOneSuccessRefreshesWithoutReportingFailure()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken token = default;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            token = (CancellationToken)args![1]!;
            return ++calls == 1 ? Task.CompletedTask : pending.Task;
        };
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { a, b } };
        var dialog = new Dialog();
        var vm = new ImagesViewModel(resources, client, dialog);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        vm.StatusRequested += (_, value) => statuses.Add(value);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.SetSelection(new[] { a.Reference, b.Reference });

        var operation = vm.BatchDeleteImagesCommand.ExecuteAsync(null);
        dialog.Confirmation.SetResult(true);
        await dialog.Completed.Task;
        // The dialog continuation need not run inline when xUnit installs a context.
        await SpinWaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        vm.CancelWorkCommand.Execute(null);
        pending.SetCanceled(token);
        await operation;
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.Contains("已删除 1", statuses[^1]);
        Assert.Contains("已取消", statuses[^1]);
    }

    [Fact]
    public async Task BatchDelete_PartialFailureAndRefreshFailureKeepBothDiagnostics()
    {
        var (client, proxy) = MakeClient();
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var c = new ImageInfo { Repository = "c", Tag = "1" };
        var calls = new List<string>();
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            var reference = (string)args![0]!;
            calls.Add(reference);
            return reference == b.Reference
                ? Task.FromException(new InvalidOperationException("delete rejected"))
                : Task.CompletedTask;
        };
        var resources = new Resources { ImageItems = new[] { a, b, c }, FailImageRefresh = true };
        var vm = new ImagesViewModel(resources, client, null);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var signals = new List<string>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { warnings.Add(warning); signals.Add("warning"); };
        vm.SetSelection(new[] { a.Reference, b.Reference, c.Reference });

        await vm.BatchDeleteImagesCommand.ExecuteAsync(null);

        Assert.Equal(3, calls.Count);
        Assert.Contains(b.Reference, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.False(vm.IsWorking);
        Assert.Contains("已删除 2 个，1 个失败", statuses[^1]);
        Assert.Contains("刷新失败", statuses[^1]);
        Assert.Equal(new[] { "success", "warning" }, signals);
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.StartsWith(statuses[^1], warning.Message);
        Assert.Contains($"{b.Reference}：delete rejected", warning.Message);
        Assert.Contains("刷新失败：refresh", warning.Message);
        Assert.Contains("手动刷新", warning.Message);
    }

    [Fact]
    public async Task BatchDelete_CancellationAndFailuresRemainVisibleWhenRefreshFails()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            calls.Add((string)args![0]!);
            if (calls.Count == 1) return Task.CompletedTask;
            if (calls.Count == 2) return Task.FromException(new InvalidOperationException("delete rejected"));
            Assert.Equal(3, calls.Count);
            entered.SetResult((CancellationToken)args![1]!);
            return pending.Task;
        };
        var a = new ImageInfo { Repository = "a", Tag = "1" };
        var b = new ImageInfo { Repository = "b", Tag = "1" };
        var c = new ImageInfo { Repository = "c", Tag = "1" };
        var d = new ImageInfo { Repository = "d", Tag = "1" };
        var resources = new Resources { ImageItems = new[] { a, b, c, d }, FailImageRefresh = true };
        var vm = new ImagesViewModel(resources, client, null);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var signals = new List<string>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => signals.Add("success");
        vm.NotifyRequested += (_, warning) => { warnings.Add(warning); signals.Add("warning"); };
        vm.SetSelection(new[] { a.Reference, b.Reference, c.Reference, d.Reference });

        var operation = vm.BatchDeleteImagesCommand.ExecuteAsync(null);
        var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelWorkCommand.Execute(null);
        pending.SetCanceled(token);
        await operation;

        Assert.Equal(3, calls.Count);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Empty(errors);
        Assert.False(vm.IsWorking);
        Assert.Contains("已取消", statuses[^1]);
        Assert.Contains("已删除 1 个，1 个失败", statuses[^1]);
        Assert.Contains("2 个取消或未处理", statuses[^1]);
        Assert.Contains("刷新失败", statuses[^1]);
        Assert.Equal(new[] { "success", "warning" }, signals);
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.StartsWith(statuses[^1], warning.Message);
        Assert.Contains($"{calls[1]}：delete rejected", warning.Message);
        Assert.Contains("刷新失败：refresh", warning.Message);
        Assert.Contains("手动刷新", warning.Message);
    }

    [Fact]
    public async Task Pull_RequestedCancellationWaitsForRealSuccessAndRefreshes()
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<(string Status, long Current, long Total)>? captured = null;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.PullImageAsync), method.Name);
            captured = (IProgress<(string Status, long Current, long Total)>?)args![1];
            return pending.Task;
        };
        var resources = new Resources();
        var vm = new ImagesViewModel(resources, client, new Dialog()) { PullReference = "alpine:latest" };
        var statuses = new List<string>();
        vm.StatusRequested += (_, value) => statuses.Add(value);

        var operation = vm.PullCommand.ExecuteAsync(null);
        Assert.True(vm.CanCancel);
        vm.CancelWorkCommand.Execute(null);
        Assert.True(vm.IsWorking);
        Assert.False(vm.CanCancel);
        pending.SetResult();
        await operation;
        var last = statuses[^1];
        captured!.Report(("late", 1, 2));
        Assert.Equal(last, statuses[^1]);
        Assert.Contains("取消未生效", last);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Pull_CancellationBeforeBackendDoesNotCallBackendOrRefresh()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var resources = new Resources();
        var vm = new ImagesViewModel(resources, client, null);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var canceled = false;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) =>
        {
            statuses.Add(status);
            if (canceled) return;
            canceled = true;
            vm.CancelWorkCommand.Execute(null);
        };
        vm.ErrorRaised += (_, error) => errors.Add(error);

        await vm.PullCommand.ExecuteAsync(null);

        Assert.True(canceled);
        Assert.Contains(statuses, status => status == "拉取已取消");
        Assert.Empty(errors);
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Pull_SynchronousBackendFailureStillRefreshesAndKeepsBothErrors()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        var backendFailure = new InvalidOperationException("pull backend");
        var refreshFailure = new InvalidOperationException("refresh");
        proxy.Handler = (_, _) => { calls++; throw backendFailure; };
        var resources = new Resources { ImageRefreshFailure = refreshFailure };
        var vm = new ImagesViewModel(resources, client, null);
        var errors = new List<Exception>();
        var successes = 0;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;

        await vm.PullCommand.ExecuteAsync(null);

        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Contains(errors, error => ReferenceEquals(error, backendFailure));
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, refreshFailure));
        Assert.Equal(0, successes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pull_FailureOrCancellationWaitsForIndependentRefresh(bool cancel)
    {
        var context = new PumpedContext();
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendFailure = new InvalidOperationException("pull backend");
        var partialImage = new ImageInfo { Repository = "partial", Tag = "1" };
        var resources = new Resources { ImageRefreshResult = refresh.Task };
        var vm = new ImagesViewModel(resources, client, null);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var successes = 0;
        var calls = 0;
        CancellationToken token = default;
        IProgress<(string Status, long Current, long Total)>? captured = null;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;
        proxy.Handler = (_, args) =>
        {
            calls++;
            captured = (IProgress<(string Status, long Current, long Total)>)args![1]!;
            token = (CancellationToken)args[2]!;
            return backend.Task;
        };

        var operation = context.Run(() => vm.PullCommand.ExecuteAsync(null));
        if (cancel)
        {
            context.Run(() => vm.CancelWorkCommand.Execute(null));
            backend.SetCanceled(token);
        }
        else backend.SetException(backendFailure);
        await context.RunOneAsync();

        Assert.Equal(1, resources.ImageRefreshes);
        Assert.True(resources.IsBusy);
        Assert.True(vm.IsWorking);
        Assert.False(operation.IsCompleted);
        const string lateProgress = "__post_completion_progress__";
        captured!.Report((lateProgress, 1, 2));
        resources.ImageItems = new[] { partialImage };
        refresh.SetResult();
        await context.RunOneAsync();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(partialImage, Assert.Single(vm.Items));
        Assert.DoesNotContain(statuses, status => status.Contains(lateProgress));
        if (cancel)
        {
            Assert.True(token.IsCancellationRequested);
            Assert.Contains(statuses, status => status == "拉取已取消");
            Assert.Empty(errors);
        }
        else
        {
            Assert.False(token.IsCancellationRequested);
            Assert.Same(backendFailure, Assert.Single(errors));
        }
        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(0, successes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("batch")]
    [InlineData("push")]
    [InlineData("push-output")]
    [InlineData("tag")]
    public async Task ImageMutation_RejectsIdentityChangedByLastSynchronousNotification(string command)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var original = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var replacement = new ImageInfo { Repository = "app", Tag = "1", Id = "222222222222" };
        var resources = new Resources { ImageItems = new[] { original } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = original, TagTarget = "app:2" };
        vm.SetSelection(new[] { original.Reference });
        var changed = false;
        void Replace()
        {
            if (changed) return;
            changed = true;
            resources.ImageItems = new[] { replacement };
            vm.SelectedItem = replacement;
        }
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy && command == "tag") Replace();
        };
        vm.StatusRequested += (_, _) => { if (command is not "tag" and not "push-output") Replace(); };
        vm.PropertyChanged += (_, args) =>
        {
            if (command == "push-output" && args.PropertyName == nameof(vm.HasPushOutput) && vm.HasPushOutput) Replace();
        };
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        await (command switch
        {
            "delete" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "push" or "push-output" => vm.PushImageCommand.ExecuteAsync(null),
            _ => vm.TagImageCommand.ExecuteAsync(null),
        });

        Assert.True(changed);
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.Contains(warnings, warning => warning.Message.Contains("变化"));
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData("delete", false)]
    [InlineData("batch", false)]
    [InlineData("tag", false)]
    [InlineData("push", false)]
    [InlineData("delete", true)]
    [InlineData("batch", true)]
    [InlineData("tag", true)]
    [InlineData("push", true)]
    [InlineData("push-output", true)]
    public async Task ImageMutation_RejectsVisibleCaseVariantAmbiguity(string command, bool afterStart)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var original = new ImageInfo { Repository = "App", Tag = "v1", Id = "111111111111" };
        var variant = new ImageInfo { Repository = "app", Tag = "v1", Id = "222222222222" };
        var resources = new Resources { ImageItems = afterStart ? new[] { original } : new[] { original, variant } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = original, TagTarget = "app:v2" };
        vm.SetSelection(new[] { original.Reference });
        var changed = !afterStart;
        void AddVariant()
        {
            if (changed) return;
            changed = true;
            resources.ImageItems = new[] { original, variant };
        }
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy && command == "tag") AddVariant();
        };
        vm.StatusRequested += (_, _) => { if (command is not "tag" and not "push-output") AddVariant(); };
        vm.PropertyChanged += (_, args) =>
        {
            if (command == "push-output" && args.PropertyName == nameof(vm.HasPushOutput) && vm.HasPushOutput) AddVariant();
        };
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        await (command switch
        {
            "delete" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "push" or "push-output" => vm.PushImageCommand.ExecuteAsync(null),
            _ => vm.TagImageCommand.ExecuteAsync(null),
        });

        Assert.True(changed);
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.Contains(warnings, warning => warning.Severity == InfoBarSeverity.Warning && warning.Message.Contains("变化"));
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("batch")]
    [InlineData("tag")]
    [InlineData("push")]
    public async Task ImageMutation_RequiresExactReferenceEvenForUniqueCaseVariant(string command)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var original = new ImageInfo { Repository = "App", Tag = "v1", Id = "111111111111" };
        var variant = new ImageInfo { Repository = "app", Tag = "v1", Id = original.Id };
        var resources = new Resources { ImageItems = new[] { original } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = original, TagTarget = "app:v2" };
        vm.SetSelection(new[] { original.Reference });
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy)
                resources.ImageItems = new[] { variant };
        };
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        await (command switch
        {
            "delete" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "push" => vm.PushImageCommand.ExecuteAsync(null),
            _ => vm.TagImageCommand.ExecuteAsync(null),
        });

        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.Contains(warnings, warning => warning.Severity == InfoBarSeverity.Warning && warning.Message.Contains("变化"));
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("batch")]
    [InlineData("tag")]
    [InlineData("push")]
    public async Task ImageMutation_AllowsUniqueExactReference(string command)
    {
        var (client, proxy) = MakeClient();
        var image = new ImageInfo { Repository = "App", Tag = "v1", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { image } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:v2" };
        vm.SetSelection(new[] { image.Reference });
        var calls = new List<string>();
        proxy.Handler = (_, args) => { calls.Add((string)args![0]!); return Task.CompletedTask; };
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        await (command switch
        {
            "delete" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "push" => vm.PushImageCommand.ExecuteAsync(null),
            _ => vm.TagImageCommand.ExecuteAsync(null),
        });

        Assert.Equal(image.Reference, Assert.Single(calls));
        Assert.Equal(command == "push" ? 0 : 1, resources.ImageRefreshes);
        Assert.Empty(warnings);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchDelete_RechecksEachRemainingIdentityAfterBackendAwait(bool addCaseVariant)
    {
        var (client, proxy) = MakeClient();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var images = new[]
        {
            new ImageInfo { Repository = "a", Tag = "1", Id = "111111111111" },
            new ImageInfo { Repository = "b", Tag = "1", Id = "222222222222" },
            new ImageInfo { Repository = "c", Tag = "1", Id = "333333333333" },
        };
        var calls = new List<string>();
        proxy.Handler = (_, args) =>
        {
            calls.Add((string)args![0]!);
            return calls.Count == 1 ? pending.Task : Task.CompletedTask;
        };
        var resources = new Resources { ImageItems = images };
        var vm = new ImagesViewModel(resources, client, null);
        vm.SetSelection(images.Select(image => image.Reference));
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        var operation = vm.BatchDeleteImagesCommand.ExecuteAsync(null);
        var first = Assert.Single(calls);
        var changed = images.First(image => image.Reference != first);
        if (addCaseVariant)
        {
            var variant = new ImageInfo { Repository = changed.Repository.ToUpperInvariant(), Tag = changed.Tag, Id = "999999999999" };
            resources.ImageItems = images.Append(variant).ToArray();
        }
        else changed.Id = "999999999999";
        pending.SetResult();
        await operation;

        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain(changed.Reference, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Contains(warnings, warning => warning.Message.Contains(changed.Reference) && warning.Message.Contains("跳过"));
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData("single", "sync", false)]
    [InlineData("single", "sync", true)]
    [InlineData("single", "async", false)]
    [InlineData("single", "async", true)]
    [InlineData("single", "cancel", false)]
    [InlineData("single", "cancel", true)]
    [InlineData("tag", "sync", false)]
    [InlineData("tag", "sync", true)]
    [InlineData("tag", "async", false)]
    [InlineData("tag", "async", true)]
    [InlineData("tag", "cancel", false)]
    [InlineData("tag", "cancel", true)]
    [InlineData("batch", "sync", false)]
    [InlineData("batch", "sync", true)]
    [InlineData("batch", "async", false)]
    [InlineData("batch", "async", true)]
    [InlineData("batch", "cancel", false)]
    [InlineData("batch", "cancel", true)]
    [InlineData("build", "sync", false)]
    [InlineData("build", "sync", true)]
    [InlineData("build", "async", false)]
    [InlineData("build", "async", true)]
    [InlineData("build", "cancel", false)]
    [InlineData("build", "cancel", true)]
    public async Task EnteredMutation_RefreshesOnceAfterFailureOrCancellation(string kind, string result, bool failRefresh)
    {
        var (client, proxy) = MakeClient();
        var image = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { image }, FailImageRefresh = failRefresh };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "app:2" };
        vm.SetSelection(new[] { image.Reference });
        var backendFailure = new InvalidOperationException("backend rejected");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var calls = 0;
        proxy.Handler = (method, args) =>
        {
            calls++;
            Assert.Equal(kind switch
            {
                "build" => nameof(IWslcClient.BuildImageAsync),
                "tag" => nameof(IWslcClient.TagImageAsync),
                _ => nameof(IWslcClient.DeleteImageAsync),
            }, method.Name);
            if (result == "sync") throw backendFailure;
            if (result == "async") return pending.Task;
            token = (CancellationToken)args![kind == "build" ? 3 : kind == "tag" ? 2 : 1]!;
            return pending.Task;
        };
        var statuses = new List<string>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var errors = new List<Exception>();
        var successes = 0;
        var observerFailure = new InvalidOperationException("observer rejected notification");
        EventHandler<bool> busy = (_, value) => resources.IsBusy = value;
        EventHandler<string> status = (_, value) => statuses.Add(value);
        EventHandler<Exception> error = (_, value) => errors.Add(value);
        EventHandler success = (_, _) => successes++;
        vm.BusyChanged += busy;
        vm.StatusRequested += status;
        if (kind is "single" or "tag") vm.ErrorRaised += (_, _) => throw observerFailure;
        vm.ErrorRaised += error;
        vm.Succeeded += success;
        if (kind == "batch") vm.NotifyRequested += (_, _) => throw observerFailure;
        vm.NotifyRequested += (_, value) => warnings.Add(value);
        build.BusyChanged += busy;
        build.StatusRequested += status;
        if (kind == "build") build.ErrorRaised += (_, _) => throw observerFailure;
        build.ErrorRaised += error;
        build.Succeeded += success;

        var operation = kind switch
        {
            "single" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            "tag" => vm.TagImageCommand.ExecuteAsync(null),
            _ => build.BuildImageCommand.ExecuteAsync(null),
        };
        if (result == "async")
        {
            Assert.False(operation.IsCompleted);
            pending.SetException(backendFailure);
        }
        else if (result == "cancel")
        {
            Assert.False(operation.IsCompleted);
            if (kind == "build") build.CancelBuildCommand.Execute(null);
            else vm.CancelWorkCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            pending.SetCanceled(token);
        }
        var escaped = await Record.ExceptionAsync(() => operation);
        var shouldEscape = ((kind is "single" or "tag") && result != "cancel") ||
            (kind == "batch" && (result != "cancel" || failRefresh));
        if (shouldEscape) Assert.Same(observerFailure, escaped);
        else Assert.Null(escaped);

        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(0, successes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
        Assert.False(build.IsBuilding);
        if (result == "cancel") Assert.Contains(statuses, value => value.Contains("已取消"));
        else if (kind == "batch") Assert.Contains(warnings, value => value.Message.Contains("backend rejected"));
        else Assert.Contains(errors, value => ReferenceEquals(value, backendFailure));
        if (failRefresh)
        {
            if (kind == "build") Assert.Contains(errors, value => value.InnerException?.Message == "refresh");
            else Assert.Contains(warnings, value => value.Message.Contains("刷新失败") && value.Message.Contains("refresh"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tag_FailureOrCancellationWaitsForIndependentRefresh(bool cancel)
    {
        var context = new PumpedContext();
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendFailure = new InvalidOperationException("tag backend");
        var original = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var partialImage = new ImageInfo { Repository = "app", Tag = "2", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { original }, ImageRefreshResult = refresh.Task };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = original, TagTarget = "app:2" };
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var successes = 0;
        var calls = 0;
        CancellationToken token = default;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.TagImageAsync), method.Name);
            calls++;
            token = (CancellationToken)args![2]!;
            return backend.Task;
        };

        var operation = context.Run(() => vm.TagImageCommand.ExecuteAsync(null));
        if (cancel)
        {
            context.Run(() => vm.CancelWorkCommand.Execute(null));
            Assert.True(token.IsCancellationRequested);
            backend.SetCanceled(token);
        }
        else backend.SetException(backendFailure);
        await context.RunOneAsync();

        Assert.Equal(1, resources.ImageRefreshes);
        Assert.True(resources.IsBusy);
        Assert.True(vm.IsWorking);
        Assert.False(operation.IsCompleted);
        resources.ImageItems = new[] { partialImage };
        refresh.SetResult();
        await context.RunOneAsync();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(partialImage, Assert.Single(vm.Items));
        if (cancel)
        {
            Assert.Contains(statuses, status => status == "打标签已取消");
            Assert.Empty(errors);
        }
        else Assert.Same(backendFailure, Assert.Single(errors));
        Assert.Equal(1, calls);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(0, successes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tag_FailureOrCancellationAndThrowingObserversStillRefreshAndReport(bool cancel)
    {
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { image }, FailImageRefresh = true };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var backendFailure = new InvalidOperationException("backend failed");
        var observerFailure = new InvalidOperationException("first observer failed");
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var successes = 0;
        CancellationToken token = default;
        proxy.Handler = (_, args) => { token = (CancellationToken)args![2]!; return backend.Task; };
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (!busy) throw new InvalidOperationException("cleanup observer failed");
        };
        vm.StatusRequested += (_, status) =>
        {
            if (cancel && status == "打标签已取消") throw observerFailure;
        };
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, _) => { if (!cancel) throw observerFailure; };
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.NotifyRequested += (_, _) => throw new InvalidOperationException("warning observer failed");
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);
        vm.Succeeded += (_, _) => successes++;

        var operation = vm.TagImageCommand.ExecuteAsync(null);
        Assert.False(operation.IsCompleted);
        if (cancel)
        {
            vm.CancelWorkCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            backend.SetCanceled(token);
        }
        else backend.SetException(backendFailure);
        var escaped = await Record.ExceptionAsync(() => operation);

        Assert.Same(observerFailure, escaped);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(0, successes);
        if (cancel)
        {
            Assert.Contains(statuses, status => status == "打标签已取消");
            Assert.Empty(errors);
        }
        else Assert.Same(backendFailure, Assert.Single(errors));
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.Contains("刷新失败：refresh", warning.Message);
        Assert.Contains(cancel ? "已取消" : "未完成", warning.Message);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task Tag_CanceledBeforeBackendEntryDoesNotRefresh()
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var image = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { image } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image, TagTarget = "app:2" };
        var statuses = new List<string>();
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.BusyChanged += (_, busy) =>
        {
            resources.IsBusy = busy;
            if (busy) vm.CancelWorkCommand.Execute(null);
        };

        await vm.TagImageCommand.ExecuteAsync(null);

        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.Contains(statuses, status => status == "打标签已取消");
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("batch")]
    [InlineData("build")]
    public async Task CanceledBeforeBackendEntry_DoesNotRefresh(string kind)
    {
        var (client, proxy) = MakeClient();
        var calls = 0;
        proxy.Handler = (_, _) => { calls++; return Task.CompletedTask; };
        var image = new ImageInfo { Repository = "app", Tag = "1", Id = "111111111111" };
        var resources = new Resources { ImageItems = new[] { image } };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = image };
        var build = new BuildViewModel(client, resources) { BuildContext = "context", BuildTag = "app:2" };
        vm.SetSelection(new[] { image.Reference });
        var canceled = false;
        EventHandler<string> cancel = (_, _) =>
        {
            if (canceled) return;
            canceled = true;
            if (kind == "build") build.CancelBuildCommand.Execute(null);
            else vm.CancelWorkCommand.Execute(null);
        };
        vm.StatusRequested += cancel;
        build.StatusRequested += cancel;
        await (kind switch
        {
            "single" => vm.DeleteImageCommand.ExecuteAsync(null),
            "batch" => vm.BatchDeleteImagesCommand.ExecuteAsync(null),
            _ => build.BuildImageCommand.ExecuteAsync(null),
        });
        Assert.True(canceled);
        Assert.Equal(0, calls);
        Assert.Equal(0, resources.ImageRefreshes);
        Assert.False(vm.IsWorking);
        Assert.False(build.IsBuilding);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("refresh-failure")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task Pull_AsyncProgressObserverFailureDoesNotHideOutcome(string result)
    {
        var context = new PumpedContext();
        var logged = new ConcurrentQueue<Exception>();
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendFailure = new InvalidOperationException("pull backend");
        var observerFailure = new InvalidOperationException("progress observer");
        var notificationFailure = new InvalidOperationException("error observer");
        var resources = new Resources { FailImageRefresh = result == "refresh-failure" };
        var vm = new ImagesViewModel(resources, client, null, logged.Enqueue);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var successes = 0;
        CancellationToken token = default;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) =>
        {
            if (status.Contains("extracting")) throw observerFailure;
            statuses.Add(status);
        };
        vm.ErrorRaised += (_, _) => throw notificationFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;
        proxy.Handler = (_, args) =>
        {
            token = (CancellationToken)args![2]!;
            ((IProgress<(string Status, long Current, long Total)>)args[1]!).Report(("extracting", 1, 2));
            return backend.Task;
        };

        var operation = context.Run(() => vm.PullCommand.ExecuteAsync(null));
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.Contains(logged, error => ReferenceEquals(error, observerFailure));
        if (result == "cancel")
        {
            context.Run(() => vm.CancelWorkCommand.Execute(null));
            backend.SetCanceled(token);
        }
        else if (result == "failure") backend.SetException(backendFailure);
        else backend.SetResult();
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.Null(await Record.ExceptionAsync(() => operation.WaitAsync(TimeSpan.FromSeconds(5))));

        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(result == "success" ? 1 : 0, successes);
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, observerFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, notificationFailure));
        if (result == "failure") Assert.Contains(errors, error => ReferenceEquals(error, backendFailure));
        if (result == "cancel") Assert.Contains(statuses, status => status.Contains("已取消"));
        if (result == "refresh-failure") Assert.Contains(errors, error => error.InnerException?.Message == "refresh");
    }

    [Fact]
    public async Task Pull_ProgressFailureSurvivesThrowingCancellationAndErrorObservers()
    {
        var context = new PumpedContext();
        var logged = new ConcurrentQueue<Exception>();
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressFailure = new InvalidOperationException("progress observer");
        var cancelFailure = new InvalidOperationException("cancellation observer");
        var errorFailure = new InvalidOperationException("error observer");
        var resources = new Resources();
        var vm = new ImagesViewModel(resources, client, null, logged.Enqueue);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        CancellationToken token = default;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) =>
        {
            if (status.Contains("extracting")) throw progressFailure;
            if (status == "拉取已取消") throw cancelFailure;
        };
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.ErrorRaised += (_, _) => throw errorFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        proxy.Handler = (_, args) =>
        {
            token = (CancellationToken)args![2]!;
            ((IProgress<(string Status, long Current, long Total)>)args[1]!).Report(("extracting", 1, 2));
            return backend.Task;
        };

        var operation = context.Run(() => vm.PullCommand.ExecuteAsync(null));
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        context.Run(() => vm.CancelWorkCommand.Execute(null));
        backend.SetCanceled(token);
        Assert.Null(await Record.ExceptionAsync(context.RunOneAsync));
        Assert.Null(await Record.ExceptionAsync(() => operation.WaitAsync(TimeSpan.FromSeconds(5))));

        Assert.Contains(statuses, status => status == "拉取已取消");
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, progressFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, progressFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, cancelFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, errorFailure));
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pull_FailureAndRefreshFailureRetainProgressAndOutcome(bool cancel)
    {
        var context = new PumpedContext();
        var logged = new ConcurrentQueue<Exception>();
        var (client, proxy) = MakeClient();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendFailure = new InvalidOperationException("pull backend");
        var progressFailure = new InvalidOperationException("progress observer");
        var notificationFailure = new InvalidOperationException("error observer");
        var refreshFailure = new InvalidOperationException("refresh");
        var resources = new Resources { ImageRefreshFailure = refreshFailure };
        var vm = new ImagesViewModel(resources, client, null, logged.Enqueue);
        var statuses = new List<string>();
        var errors = new List<Exception>();
        var successes = 0;
        CancellationToken token = default;
        vm.BusyChanged += (_, busy) => resources.IsBusy = busy;
        vm.StatusRequested += (_, status) =>
        {
            if (status.Contains("extracting")) throw progressFailure;
            statuses.Add(status);
        };
        vm.ErrorRaised += (_, _) => throw notificationFailure;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.Succeeded += (_, _) => successes++;
        proxy.Handler = (_, args) =>
        {
            token = (CancellationToken)args![2]!;
            ((IProgress<(string Status, long Current, long Total)>)args[1]!).Report(("extracting", 1, 2));
            return backend.Task;
        };

        var operation = context.Run(() => vm.PullCommand.ExecuteAsync(null));
        await context.RunOneAsync();
        if (cancel)
        {
            context.Run(() => vm.CancelWorkCommand.Execute(null));
            backend.SetCanceled(token);
        }
        else backend.SetException(backendFailure);
        await context.RunOneAsync();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        if (cancel) Assert.Contains(statuses, status => status == "拉取已取消");
        else Assert.Contains(errors, error => ReferenceEquals(error, backendFailure));
        Assert.Contains(statuses, status => status.Contains("刷新失败") &&
            status.Contains(cancel ? "拉取已取消" : "拉取未完成"));
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, refreshFailure));
        Assert.Contains(errors, error => ReferenceEquals(error.InnerException, progressFailure));
        Assert.Contains(logged, error => ReferenceEquals(error, notificationFailure));
        Assert.Equal(1, resources.ImageRefreshes);
        Assert.Equal(0, successes);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Progress_PostFailureIsLoggedRetriedAndReportedOnce(bool buffered, bool enqueueBeforeThrow)
    {
        var previous = SynchronizationContext.Current;
        var context = new ThrowingPostContext(enqueueBeforeThrow);
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var logged = new List<Exception>();
            void Log(Exception error) { logged.Add(error); throw new InvalidOperationException("logger"); }
            var consumed = new List<string>();
            var lineProgress = new BufferedLineProgress(consumed.Add, Log);
            var latestProgress = new LatestProgress<string>(consumed.Add, Log);
            if (buffered) { lineProgress.Report("one"); lineProgress.Report("two"); }
            else { latestProgress.Report("one"); latestProgress.Report("two"); }
            Assert.Single(logged);
            if (enqueueBeforeThrow)
            {
                context.RunOne(); // A callback enqueued by a failed Post is stale.
                Assert.Empty(consumed);
            }
            context.RunOne();
            Assert.Equal(buffered ? "one\ntwo\n" : "two", Assert.Single(consumed));
            var failure = buffered
                ? Record.Exception(lineProgress.Complete)
                : Record.Exception(latestProgress.Complete);
            Assert.Same(context.Failure, failure);
            Assert.Null(buffered ? Record.Exception(lineProgress.Complete) : Record.Exception(latestProgress.Complete));
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void ProgressBuffers_AreBoundedCoalescedAndIgnoreLateReports()
    {
        var oldContext = SynchronizationContext.Current;
        var context = new QueuedContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var output = "";
            var lines = new BufferedLineProgress(batch => output = BoundedOutput.Append(output, batch));
            for (var i = 0; i < 1000; i++) lines.Report(new string('x', 1000));
            Assert.Equal(1, context.Pending);
            lines.Complete();
            Assert.InRange(output.Length, 1, BoundedOutput.MaxChars);
            var before = output;
            lines.Report("late");
            context.Drain();
            Assert.Equal(before, output);

            var values = new List<int>();
            var latest = new LatestProgress<int>(values.Add);
            for (var i = 0; i < 1000; i++) latest.Report(i);
            Assert.Equal(1, context.Pending);
            context.Drain();
            Assert.Equal(new[] { 999 }, values);
            latest.Report(1000);
            latest.Complete();
            context.Drain();
            latest.Report(1001);
            Assert.Equal(new[] { 999 }, values);
            Assert.Equal(0, context.Pending);
        }
        finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
    }

    private static async Task SpinWaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static (IWslcClient Client, ClientProxy Proxy) MakeClient()
    {
        var client = DispatchProxy.Create<IWslcClient, ClientProxy>();
        return (client, (ClientProxy)client);
    }

    public class ClientProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => throw new NotImplementedException();
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private sealed class Dialog : IDialogService
    {
        public readonly TaskCompletionSource<bool> Confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ConfirmCalls { get; private set; }
        public async Task<bool> ConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
        {
            ConfirmCalls++;
            var result = await Confirmation.Task;
            Completed.SetResult();
            return result;
        }
    }

    private sealed class Resources : IResourceAccess
    {
        public bool IsBusy { get; set; }
        public IReadOnlyList<ImageInfo> ImageItems { get; set; } = Array.Empty<ImageInfo>();
        public IReadOnlyList<ImageInfo> Images => ImageItems;
        public IReadOnlyList<ContainerInfo> Containers => Array.Empty<ContainerInfo>();
        public IReadOnlyList<NetworkInfo> Networks => Array.Empty<NetworkInfo>();
        public IReadOnlyList<VolumeInfo> Volumes => Array.Empty<VolumeInfo>();
        public IReadOnlyList<StatInfo> Stats => Array.Empty<StatInfo>();
        public int ImageRefreshes { get; private set; }
        public bool FailImageRefresh { get; set; }
        public Exception? ImageRefreshFailure { get; set; }
        public Task? ImageRefreshResult { get; set; }
        public Task RefreshImagesAsync()
        {
            ImageRefreshes++;
            if (ImageRefreshFailure is not null) return Task.FromException(ImageRefreshFailure);
            if (ImageRefreshResult is not null) return ImageRefreshResult;
            return FailImageRefresh ? Task.FromException(new InvalidOperationException("refresh")) : Task.CompletedTask;
        }
        public Task RefreshContainersAsync() => Task.CompletedTask;
        public Task RefreshNetworksAsync() => Task.CompletedTask;
        public Task RefreshVolumesAsync() => Task.CompletedTask;
        public Task RefreshStatsAsync() => Task.CompletedTask;
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public int Pending => _queue.Count;
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
        public void Drain()
        {
            while (_queue.TryDequeue(out var item)) item.Callback(item.State);
        }
    }

    private sealed class ThrowingPostContext(bool enqueueBeforeThrow) : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private bool _first = true;
        public Exception Failure { get; } = new InvalidOperationException("Post failed");

        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (_first)
            {
                _first = false;
                if (enqueueBeforeThrow) _queue.Enqueue((callback, state));
                throw Failure;
            }
            _queue.Enqueue((callback, state));
        }

        public void RunOne()
        {
            Assert.True(_queue.TryDequeue(out var item));
            item.Callback(item.State);
        }
    }

    // Deterministically executes one posted callback at a time, including task
    // continuations, without sleeps or an ambient UI dispatcher.
    private sealed class PumpedContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly SemaphoreSlim _available = new(0);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _queue.Enqueue((callback, state));
            _available.Release();
        }

        public T Run<T>(Func<T> action)
        {
            var previous = Current;
            try { SetSynchronizationContext(this); return action(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void Run(Action action) => Run(() => { action(); return true; });

        public async Task RunOneAsync()
        {
            await _available.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.True(_queue.TryDequeue(out var item), "No callback was posted before the deadline.");
            Run(() => item.Callback(item.State));
        }
    }
}
