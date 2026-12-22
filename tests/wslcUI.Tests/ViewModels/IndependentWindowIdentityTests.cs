using System.Reflection;
using wslcUI;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using wslcUI.Views;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class IndependentWindowIdentityTests
{
    private static readonly string IdA = new('a', 64);
    private static readonly string IdB = new('b', 64);

    private static ContainerInfo Container(string id, string name = "same") =>
        new() { Id = id, Name = name, Status = "Running" };

    [Theory]
    [InlineData(TerminalWindow.Mode.Exec)]
    [InlineData(TerminalWindow.Mode.Attach)]
    public async Task InteractivePreflightRejectsSameNameReplacement(TerminalWindow.Mode mode)
    {
        var original = Container(IdA);
        IReadOnlyCollection<ContainerInfo> current = new[] { original };
        var identity = ContainerActions.CaptureIdentity(original, () => current);
        var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? launched = null;
        var opening = ContainerActions.LaunchAfterPreflightAsync(identity, () => true, () => probe.Task,
            id => launched = TerminalWindow.BuildCommand("wslc", id, mode));

        current = new[] { Container(IdB) };
        probe.SetResult(true);

        Assert.False(await opening);
        Assert.Null(launched);
    }

    [Theory]
    [InlineData(TerminalWindow.Mode.Exec)]
    [InlineData(TerminalWindow.Mode.Attach)]
    public async Task InteractivePreflightRejectsSelectionChange(TerminalWindow.Mode mode)
    {
        var original = Container(IdA);
        var identity = ContainerActions.CaptureIdentity(original, () => new[] { original });
        var selected = true;
        var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launched = false;
        var opening = ContainerActions.LaunchAfterPreflightAsync(identity, () => selected, () => probe.Task,
            id => { _ = TerminalWindow.BuildCommand("wslc", id, mode); launched = true; });
        selected = false;
        probe.SetResult(true);
        Assert.False(await opening);
        Assert.False(launched);
    }

    [Theory]
    [InlineData(TerminalWindow.Mode.Exec)]
    [InlineData(TerminalWindow.Mode.Attach)]
    public async Task InteractiveCommandUsesCapturedIdNotDisplayName(TerminalWindow.Mode mode)
    {
        var original = Container(IdA);
        var identity = ContainerActions.CaptureIdentity(original, () => new[] { original });
        string? launched = null;
        Assert.True(await ContainerActions.LaunchAfterPreflightAsync(identity, () => true,
            () => Task.FromResult(true), id => launched = TerminalWindow.BuildCommand("wslc", id, mode)));
        Assert.NotNull(launched);
        Assert.Contains(IdA, launched!);
        Assert.DoesNotContain(original.Name, launched!);
        Assert.Contains(mode == TerminalWindow.Mode.Exec ? "exec -it" : "attach", launched!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-container-id")]
    public async Task UnusableIdRejectsInteractiveBeforeProbe(string invalidId)
    {
        var original = Container(invalidId);
        var identity = ContainerActions.CaptureIdentity(original, () => new[] { original });
        var probed = false;
        var opened = await ContainerActions.LaunchAfterPreflightAsync(identity, () => true,
            () => { probed = true; return Task.FromResult(true); }, _ => throw new Exception("must not launch"));
        Assert.False(opened);
        Assert.False(probed);
    }

    [Fact]
    public void DuplicateIdOrNameInvalidatesLease()
    {
        var original = Container(IdA[..12]);
        IReadOnlyCollection<ContainerInfo> current = new[] { original };
        var identity = ContainerActions.CaptureIdentity(original, () => current);
        Assert.True(identity.IsCurrent());
        current = new[] { original, Container(IdA[..12] + new string('b', 52), "different") };
        Assert.False(identity.IsCurrent());
        current = new[] { original, Container(IdB) };
        Assert.False(identity.IsCurrent());
        current = new[] { original, Container("", "untrusted") };
        Assert.False(identity.IsCurrent());
    }

    [Theory]
    [InlineData(TerminalWindow.Mode.Exec)]
    [InlineData(TerminalWindow.Mode.Attach)]
    public async Task AmbiguousInteractiveIdentityDoesNotProbeOrLaunch(TerminalWindow.Mode mode)
    {
        var original = Container(IdA[..12]);
        var collision = Container(IdA[..12] + new string('b', 52), "other");
        var identity = ContainerActions.CaptureIdentity(original, () => new[] { original, collision });
        var probed = false;
        var launched = false;
        var result = await ContainerActions.LaunchAfterPreflightAsync(identity, () => true,
            () => { probed = true; return Task.FromResult(true); },
            id => { _ = TerminalWindow.BuildCommand("wslc", id, mode); launched = true; });
        Assert.False(result);
        Assert.False(probed);
        Assert.False(launched);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("delete")]
    [InlineData("upload")]
    [InlineData("download")]
    public async Task RecreatedContainerInBackendBlocksEveryFileOperation(string operation)
    {
        using var fixture = new Fixture();
        // The main list has not refreshed; only the backend sees the replacement.
        fixture.Backend.Snapshot = new[] { Container(IdB) };
        await fixture.RunAsync(operation);
        Assert.Empty(fixture.Backend.Calls);
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("delete")]
    [InlineData("upload")]
    [InlineData("download")]
    public async Task CurrentListReplacementDuringBackendCheckBlocksEveryFileOperation(string operation)
    {
        using var fixture = new Fixture();
        var snapshot = new TaskCompletionSource<IReadOnlyList<ContainerInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.ListHandler = _ => snapshot.Task;
        var work = fixture.RunAsync(operation);
        fixture.Current = new[] { Container(IdB) };
        snapshot.SetResult(new[] { Container(IdA) });
        await work;
        Assert.Empty(fixture.Backend.Calls);
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("delete")]
    [InlineData("upload")]
    [InlineData("download")]
    public async Task BackendReplacementDuringCheckBlocksEveryFileOperation(string operation)
    {
        using var fixture = new Fixture();
        var snapshot = new TaskCompletionSource<IReadOnlyList<ContainerInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.ListHandler = _ => snapshot.Task;
        var work = fixture.RunAsync(operation);
        snapshot.SetResult(new[] { Container(IdB) });
        await work;
        Assert.Empty(fixture.Backend.Calls);
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("download")]
    public async Task EntryChangeDuringBackendCheckPreventsDispatch(string operation)
    {
        using var fixture = new Fixture();
        var snapshot = new TaskCompletionSource<IReadOnlyList<ContainerInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.ListHandler = _ => snapshot.Task;
        var work = fixture.RunAsync(operation);
        fixture.Vm.SelectedEntry = null;
        snapshot.SetResult(new[] { Container(IdA) });
        await work;
        Assert.Empty(fixture.Backend.Calls);
    }

    [Fact]
    public async Task ListResultIsNotPublishedWhenBackendChangesDuringDirectoryRead()
    {
        using var fixture = new Fixture();
        var directory = new TaskCompletionSource<IReadOnlyList<ContainerFileEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.ListDirectoryHandler = () => directory.Task;
        var originalEntries = fixture.Vm.Entries;
        var work = fixture.Vm.RefreshCommand.ExecuteAsync(null);
        fixture.Backend.Snapshot = new[] { Container(IdB) };
        directory.SetResult(new[] { new ContainerFileEntry { Name = "stale" } });
        await work;
        Assert.Same(originalEntries, fixture.Vm.Entries);
        Assert.DoesNotContain(fixture.Vm.Entries, e => e.Name == "stale");
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    [Fact]
    public async Task FileOperationsSendOnlyCapturedId()
    {
        using var fixture = new Fixture();
        await fixture.Vm.RefreshCommand.ExecuteAsync(null);
        fixture.Vm.SelectedEntry = fixture.Vm.Entries.Single();
        await fixture.Vm.DownloadAsync(fixture.Entry, "out", "/", "file", ContainerFileKind.File);
        await fixture.Vm.UploadAsync(new[] { "in" }, "/");
        fixture.Vm.SelectedEntry = fixture.Vm.Entries.Single();
        await fixture.Vm.DeleteCommand.ExecuteAsync(null);

        Assert.Contains(fixture.Backend.Calls, c => c.Method == nameof(IWslcClient.ListDirectoryAsync));
        Assert.Contains(fixture.Backend.Calls, c => c.Method == nameof(IWslcClient.CopyFromContainerAsync));
        Assert.Contains(fixture.Backend.Calls, c => c.Method == nameof(IWslcClient.CopyToContainerAsync));
        Assert.Contains(fixture.Backend.Calls, c => c.Method == nameof(IWslcClient.DeletePathAsync));
        Assert.All(fixture.Backend.Calls, c => Assert.Equal(IdA, c.Target));
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("backend")]
    [InlineData("selection")]
    [InlineData("kind")]
    [InlineData("disposed")]
    public async Task DeleteRevalidatesAfterConfirmation(string change)
    {
        using var fixture = new Fixture();
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Vm.ConfirmAsync = (_, _) => confirm.Task;
        var work = fixture.Vm.DeleteCommand.ExecuteAsync(null);
        if (change == "replacement") fixture.Current = new[] { Container(IdB) };
        if (change == "backend") fixture.Backend.Snapshot = new[] { Container(IdB) };
        if (change == "selection") fixture.Vm.SelectedEntry = null;
        if (change == "kind") fixture.Entry.Kind = ContainerFileKind.Directory;
        if (change == "disposed") fixture.Vm.Dispose();
        confirm.SetResult(true);
        await work;
        Assert.Empty(fixture.Backend.Calls);
    }

    [Fact]
    public async Task PickerResultsAreRejectedWhenDirectoryOrEntryChanged()
    {
        using var fixture = new Fixture();
        var oldEntry = fixture.Entry;
        fixture.Vm.CurrentPath = "/other";
        await fixture.Vm.UploadAsync(new[] { "in" }, "/");
        await fixture.Vm.DownloadAsync(oldEntry, "out", "/", "file", ContainerFileKind.File);
        fixture.Vm.CurrentPath = "/";
        fixture.Vm.SelectedEntry = new ContainerFileEntry { Name = "file" };
        await fixture.Vm.DownloadAsync(oldEntry, "out", "/", "file", ContainerFileKind.File);
        fixture.Vm.SelectedEntry = oldEntry;
        oldEntry.Kind = ContainerFileKind.Directory;
        await fixture.Vm.DownloadAsync(oldEntry, "out", "/", "file", ContainerFileKind.File);
        Assert.Empty(fixture.Backend.Calls);
    }

    [Fact]
    public async Task DeleteRechecksIdentityAfterSynchronousStatusNotification()
    {
        using var fixture = new Fixture();
        fixture.Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ContainerFilesViewModel.Status) &&
                fixture.Vm.Status.StartsWith("删除 ", StringComparison.Ordinal))
                fixture.Current = new[] { Container(IdB) };
        };
        await fixture.Vm.DeleteCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Backend.Calls);
    }

    [Fact]
    public async Task ReentrantDirectoryPublishDoesNotPairOldEntriesWithAnotherPath()
    {
        using var fixture = new Fixture();
        fixture.Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ContainerFilesViewModel.CurrentPath) &&
                fixture.Vm.CurrentPath == "/wanted")
                fixture.Vm.CurrentPath = "/changed";
        };
        fixture.Vm.PathInput = "/wanted";
        await fixture.Vm.NavigateCommand.ExecuteAsync(null);
        fixture.Vm.SelectedEntry = fixture.Entry;
        await fixture.Vm.DeleteCommand.ExecuteAsync(null);
        await fixture.Vm.UploadAsync(new[] { "in" }, "/changed");
        await fixture.Vm.DownloadAsync(fixture.Entry, "out", "/changed", "file", ContainerFileKind.File);
        Assert.DoesNotContain(fixture.Backend.Calls, c => c.Method == nameof(IWslcClient.DeletePathAsync) ||
            c.Method == nameof(IWslcClient.CopyToContainerAsync) || c.Method == nameof(IWslcClient.CopyFromContainerAsync));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("upload")]
    public async Task SuccessfulMutationAndFailedRefreshAreReportedSeparately(string operation)
    {
        using var fixture = new Fixture();
        fixture.Backend.ListDirectoryHandler = () =>
            Task.FromException<IReadOnlyList<ContainerFileEntry>>(new InvalidOperationException("refresh failed"));
        await fixture.RunAsync(operation);
        Assert.Contains(fixture.Backend.Calls, c => c.Method == (operation == "delete"
            ? nameof(IWslcClient.DeletePathAsync) : nameof(IWslcClient.CopyToContainerAsync)));
        Assert.Contains(operation == "delete" ? "已删除" : "已上传", fixture.Vm.Status);
        Assert.Contains("刷新目录失败", fixture.Vm.Status);
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    [Fact]
    public async Task UploadRechecksBackendBetweenFilesAndReportsPartialCompletion()
    {
        using var fixture = new Fixture();
        var firstCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.CopyToHandler = () => firstCopy.Task;
        var upload = fixture.Vm.UploadAsync(new[] { "first", "second" }, "/");
        Assert.Single(fixture.Backend.Calls);
        fixture.Backend.Snapshot = new[] { Container(IdB) };
        firstCopy.SetResult();
        await upload;
        Assert.Single(fixture.Backend.Calls);
        Assert.Equal(IdA, fixture.Backend.Calls[0].Target);
        Assert.Contains("1/2", fixture.Vm.Status);
        Assert.True(fixture.Vm.IsErrorOpen);
    }

    private sealed class Fixture : IDisposable
    {
        internal ContainerInfo Original { get; } = Container(IdA);
        internal IReadOnlyCollection<ContainerInfo> Current { get; set; }
        internal ContainerFileEntry Entry { get; } = new() { Name = "file", Kind = ContainerFileKind.File };
        internal FileClientProxy Backend { get; }
        internal ContainerFilesViewModel Vm { get; }

        internal Fixture()
        {
            Current = new[] { Original };
            var client = DispatchProxy.Create<IWslcClient, FileClientProxy>();
            Backend = (FileClientProxy)client;
            Backend.Snapshot = new[] { Original };
            Backend.Entries = new[] { Entry };
            var identity = ContainerActions.CaptureIdentity(Original, () => Current);
            Vm = new ContainerFilesViewModel(client, identity) { ConfirmAsync = (_, _) => Task.FromResult(true) };
            Vm.Entries.Add(Entry);
            Vm.SelectedEntry = Entry;
        }

        internal Task RunAsync(string operation) => operation switch
        {
            "list" => Vm.RefreshCommand.ExecuteAsync(null),
            "delete" => Vm.DeleteCommand.ExecuteAsync(null),
            "upload" => Vm.UploadAsync(new[] { "in" }, "/"),
            "download" => Vm.DownloadAsync(Entry, "out", "/", "file", ContainerFileKind.File),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        public void Dispose() => Vm.Dispose();
    }

    public class FileClientProxy : DispatchProxy
    {
        internal record FileCall(string Method, string Target);
        internal IReadOnlyList<ContainerInfo> Snapshot { get; set; } = Array.Empty<ContainerInfo>();
        internal IReadOnlyList<ContainerFileEntry> Entries { get; set; } = Array.Empty<ContainerFileEntry>();
        internal Func<CancellationToken, Task<IReadOnlyList<ContainerInfo>>>? ListHandler { get; set; }
        internal Func<Task<IReadOnlyList<ContainerFileEntry>>>? ListDirectoryHandler { get; set; }
        internal Func<Task>? CopyToHandler { get; set; }
        internal List<FileCall> Calls { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!.Name;
            var input = args!;
            if (method == nameof(IWslcClient.ListContainersAsync))
                return ListHandler?.Invoke((CancellationToken)input[0]!) ?? Task.FromResult(Snapshot);
            Calls.Add(new FileCall(method, (string)input[0]!));
            return method switch
            {
                nameof(IWslcClient.ListDirectoryAsync) => ListDirectoryHandler?.Invoke() ?? Task.FromResult(Entries),
                nameof(IWslcClient.CopyToContainerAsync) => CopyToHandler?.Invoke() ?? Task.CompletedTask,
                nameof(IWslcClient.CopyFromContainerAsync) or nameof(IWslcClient.DeletePathAsync) => Task.CompletedTask,
                _ => throw new InvalidOperationException($"Unexpected client method {method}"),
            };
        }
    }
}
