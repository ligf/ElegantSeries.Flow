using Microsoft.Extensions.DependencyInjection;
using ElegantSeries.Flow.Extensions;
using ElegantSeries.Flow.Navigation;
using ElegantSeries.Flow.ViewModels;

namespace ElegantSeries.Flow.Tests;

/// <summary>
/// Service-side dispatch to the strongly-typed lifecycle callbacks. The
/// ViewModels here deliberately use the shapes consumers actually write —
/// above all the "double-written" shape, where the class declares the
/// untyped callback next to the typed one (what Visual Studio's
/// "implement interface" generates). That shape shadows the interfaces'
/// default implementations, so only explicit service-side dispatch can
/// honor the typed contract for it.
/// </summary>
public class NavigationServiceTypedDispatchTests
{
    private static INavigationService CreateService<TViewModel>()
        where TViewModel : class, INavigationViewModel
    {
        var services = new ServiceCollection();
        services.AddElegantSeriesFlow();
        services.AddTransient<TViewModel>();
        return services.BuildServiceProvider().GetRequiredService<INavigationService>();
    }

    public sealed class DispatchParam
    {
        public DispatchParam(int value) => Value = value;
        public int Value { get; }
    }

    // ── Double-written async (the reported shape) ────────────────

    private sealed class DoubleWrittenAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        public Task OnNavigatedToAsync(DispatchParam parameter, CancellationToken cancellationToken)
        {
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            UntypedCallCount++;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task DoubleWrittenAsync_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<DoubleWrittenAsyncViewModel>();
        var param = new DispatchParam(42);

        var result = await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (DoubleWrittenAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    [Fact]
    public async Task DoubleWrittenAsync_MismatchedParam_ThrowsArgumentException()
    {
        var svc = CreateService<DoubleWrittenAsyncViewModel>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, string>("wrong"));

        Assert.Contains("type mismatch", ex.Message);
        var vm = (DoubleWrittenAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Null(vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    // ── Double-written sync ──────────────────────────────────────

    private sealed class DoubleWrittenSyncViewModel
        : NavigationViewModelBase, INavigationAware<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        public void OnNavigatedTo(DispatchParam parameter) => TypedReceived = parameter;

        public void OnNavigatedTo(object? parameter) => UntypedCallCount++;

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task DoubleWrittenSync_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<DoubleWrittenSyncViewModel>();
        var param = new DispatchParam(7);

        var result = await svc.NavigateToAsync<DoubleWrittenSyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (DoubleWrittenSyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    [Fact]
    public async Task DoubleWrittenSync_MismatchedParam_ThrowsArgumentException()
    {
        var svc = CreateService<DoubleWrittenSyncViewModel>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<DoubleWrittenSyncViewModel, string>("wrong"));

        Assert.Contains("type mismatch", ex.Message);
        var vm = (DoubleWrittenSyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Null(vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    // ── Untyped-only ViewModel: behavior unchanged ───────────────

    private sealed class UntypedOnlyAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync
    {
        public object? Received { get; private set; }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            Received = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task UntypedOnly_ReceivesParameterAsBefore()
    {
        var svc = CreateService<UntypedOnlyAsyncViewModel>();
        var param = new DispatchParam(3);

        var result = await svc.NavigateToAsync<UntypedOnlyAsyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (UntypedOnlyAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.Received);
    }

    // ── Null parameter ───────────────────────────────────────────

    private sealed class DoubleWrittenStringAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<string>
    {
        public bool TypedCalled { get; private set; }
        public string? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        public Task OnNavigatedToAsync(string parameter, CancellationToken cancellationToken)
        {
            TypedCalled = true;
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            UntypedCallCount++;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task NullParam_ReferenceTypedParam_InvokesTypedWithNull()
    {
        var svc = CreateService<DoubleWrittenStringAsyncViewModel>();

        var result = await svc.NavigateToAsync<DoubleWrittenStringAsyncViewModel>();

        Assert.True(result);
        var vm = (DoubleWrittenStringAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.True(vm.TypedCalled);
        Assert.Null(vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    private sealed class DoubleWrittenNullableIntAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<int?>
    {
        public bool TypedCalled { get; private set; }
        public int? TypedReceived { get; private set; }

        public Task OnNavigatedToAsync(int? parameter, CancellationToken cancellationToken)
        {
            TypedCalled = true;
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task NullParam_NullableValueTypedParam_InvokesTypedWithNull()
    {
        var svc = CreateService<DoubleWrittenNullableIntAsyncViewModel>();

        var result = await svc.NavigateToAsync<DoubleWrittenNullableIntAsyncViewModel>();

        Assert.True(result);
        var vm = (DoubleWrittenNullableIntAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.True(vm.TypedCalled);
        Assert.Null(vm.TypedReceived);
    }

    private sealed class DoubleWrittenIntAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<int>
    {
        public bool TypedCalled { get; private set; }

        public Task OnNavigatedToAsync(int parameter, CancellationToken cancellationToken)
        {
            TypedCalled = true;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task NullParam_ValueTypedParam_ThrowsArgumentException()
    {
        var svc = CreateService<DoubleWrittenIntAsyncViewModel>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<DoubleWrittenIntAsyncViewModel>());

        Assert.Contains("type mismatch", ex.Message);
        var vm = (DoubleWrittenIntAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.False(vm.TypedCalled);
    }

    // ── Explicit untyped implementation ──────────────────────────

    private sealed class ExplicitUntypedAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int ExplicitUntypedCallCount { get; private set; }

        public Task OnNavigatedToAsync(DispatchParam parameter, CancellationToken cancellationToken)
        {
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        Task INavigationAwareAsync.OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            ExplicitUntypedCallCount++;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ExplicitUntyped_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<ExplicitUntypedAsyncViewModel>();
        var param = new DispatchParam(11);

        var result = await svc.NavigateToAsync<ExplicitUntypedAsyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (ExplicitUntypedAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.ExplicitUntypedCallCount);
    }

    // ── Typed on a base class, untyped written on the derived ────

    private class BaseTypedAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }

        public Task OnNavigatedToAsync(DispatchParam parameter, CancellationToken cancellationToken)
        {
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // The derived class re-declares the untyped interface (a common shape
    // when a consumer adds the interface to the derived class without
    // noticing the base already carries it): the interface map is then
    // recomputed for the derived class and its untyped method wins over
    // the default implementation.
    private sealed class DerivedDoubleWrittenAsyncViewModel
        : BaseTypedAsyncViewModel, INavigationAwareAsync
    {
        public int UntypedCallCount { get; private set; }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            UntypedCallCount++;
            return Task.CompletedTask;
        }
    }

    // ── Explicit typed implementation ────────────────────────────

    private sealed class ExplicitTypedAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        Task INavigationAwareAsync<DispatchParam>.OnNavigatedToAsync(
            DispatchParam parameter, CancellationToken cancellationToken)
        {
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            UntypedCallCount++;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ExplicitTyped_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<ExplicitTypedAsyncViewModel>();
        var param = new DispatchParam(13);

        var result = await svc.NavigateToAsync<ExplicitTypedAsyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (ExplicitTypedAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    // ── Explicit untyped implementation (sync) ───────────────────

    private sealed class ExplicitUntypedSyncViewModel
        : NavigationViewModelBase, INavigationAware<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int ExplicitUntypedCallCount { get; private set; }

        public void OnNavigatedTo(DispatchParam parameter) => TypedReceived = parameter;

        void INavigationAware.OnNavigatedTo(object? parameter) => ExplicitUntypedCallCount++;

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task ExplicitUntypedSync_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<ExplicitUntypedSyncViewModel>();
        var param = new DispatchParam(17);

        var result = await svc.NavigateToAsync<ExplicitUntypedSyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (ExplicitUntypedSyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.ExplicitUntypedCallCount);
    }

    // ── Null parameter (sync) ────────────────────────────────────

    private sealed class NullSyncViewModel : NavigationViewModelBase, INavigationAware<DispatchParam>
    {
        public bool TypedCalled { get; private set; }
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        public void OnNavigatedTo(DispatchParam parameter)
        {
            TypedCalled = true;
            TypedReceived = parameter;
        }

        public void OnNavigatedTo(object? parameter) => UntypedCallCount++;

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task NullParamSync_ReferenceTypedParam_InvokesTypedWithNull()
    {
        var svc = CreateService<NullSyncViewModel>();

        var result = await svc.NavigateToAsync<NullSyncViewModel>();

        Assert.True(result);
        var vm = (NullSyncViewModel)svc.GetCurrentViewModel()!;
        Assert.True(vm.TypedCalled);
        Assert.Null(vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    private sealed class NullValueSyncViewModel : NavigationViewModelBase, INavigationAware<int>
    {
        public void OnNavigatedTo(int parameter) { }

        public void OnNavigatedTo(object? parameter) { }

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task NullParamSync_ValueTypedParam_ThrowsArgumentException()
    {
        var svc = CreateService<NullValueSyncViewModel>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<NullValueSyncViewModel>());

        Assert.Contains("type mismatch", ex.Message);
    }

    // ── Explicit typed implementation (sync) ─────────────────────

    private sealed class ExplicitTypedSyncViewModel
        : NavigationViewModelBase, INavigationAware<DispatchParam>
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        void INavigationAware<DispatchParam>.OnNavigatedTo(DispatchParam parameter)
            => TypedReceived = parameter;

        public void OnNavigatedTo(object? parameter) => UntypedCallCount++;

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task ExplicitTypedSync_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<ExplicitTypedSyncViewModel>();
        var param = new DispatchParam(23);

        var result = await svc.NavigateToAsync<ExplicitTypedSyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (ExplicitTypedSyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    // ── Refresh reactivation (the second delivery call site) ────

    [Fact]
    public async Task Refresh_DoubleWritten_InvokesTypedWithNewParameter()
    {
        var svc = CreateService<DoubleWrittenAsyncViewModel>();
        await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, DispatchParam>(new DispatchParam(1));

        var refreshed = new DispatchParam(2);
        var result = await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, DispatchParam>(
            refreshed, refreshIfActive: true);

        Assert.True(result);
        var vm = (DoubleWrittenAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(refreshed, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    [Fact]
    public async Task Refresh_DoubleWritten_MismatchedParam_ThrowsArgumentException()
    {
        var svc = CreateService<DoubleWrittenAsyncViewModel>();
        await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, DispatchParam>(new DispatchParam(1));

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<DoubleWrittenAsyncViewModel, string>(
                "wrong", refreshIfActive: true));

        Assert.Contains("type mismatch", ex.Message);
    }

    // ── Typed interface reached through an intermediate interface ─

    private interface IWorkspaceAware : INavigationAwareAsync<DispatchParam>
    {
    }

    private sealed class IntermediateInterfaceViewModel
        : NavigationViewModelBase, IWorkspaceAware
    {
        public DispatchParam? TypedReceived { get; private set; }
        public int UntypedCallCount { get; private set; }

        public Task OnNavigatedToAsync(DispatchParam parameter, CancellationToken cancellationToken)
        {
            TypedReceived = parameter;
            return Task.CompletedTask;
        }

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
        {
            UntypedCallCount++;
            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task IntermediateInterface_MatchingParam_InvokesTypedOnly()
    {
        var svc = CreateService<IntermediateInterfaceViewModel>();
        var param = new DispatchParam(31);

        var result = await svc.NavigateToAsync<IntermediateInterfaceViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (IntermediateInterfaceViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

    [Fact]
    public async Task IntermediateInterface_MismatchedParam_ThrowsArgumentException()
    {
        var svc = CreateService<IntermediateInterfaceViewModel>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            async () => await svc.NavigateToAsync<IntermediateInterfaceViewModel, string>("wrong"));

        Assert.Contains("type mismatch", ex.Message);
    }

    // ── Typed callback throws: original exception surfaces ───────

    private sealed class ThrowingTypedAsyncViewModel
        : NavigationViewModelBase, INavigationAwareAsync<DispatchParam>
    {
        public Task OnNavigatedToAsync(DispatchParam parameter, CancellationToken cancellationToken)
            => throw new InvalidOperationException("typed async boom");

        public Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task OnNavigatedFromAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ThrowingTypedAsync_CallbackExceptionSurfacesUnwrapped()
    {
        var svc = CreateService<ThrowingTypedAsyncViewModel>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await svc.NavigateToAsync<ThrowingTypedAsyncViewModel, DispatchParam>(new DispatchParam(1)));

        Assert.Equal("typed async boom", ex.Message);
    }

    private sealed class ThrowingTypedSyncViewModel
        : NavigationViewModelBase, INavigationAware<DispatchParam>
    {
        public void OnNavigatedTo(DispatchParam parameter)
            => throw new InvalidOperationException("typed sync boom");

        public void OnNavigatedTo(object? parameter) { }

        public void OnNavigatedFrom() { }
    }

    [Fact]
    public async Task ThrowingTypedSync_CallbackExceptionSurfacesUnwrapped()
    {
        var svc = CreateService<ThrowingTypedSyncViewModel>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await svc.NavigateToAsync<ThrowingTypedSyncViewModel, DispatchParam>(new DispatchParam(1)));

        Assert.Equal("typed sync boom", ex.Message);
    }

    [Fact]
    public async Task BaseClassTyped_DerivedUntyped_InvokesTypedOnly()
    {
        var svc = CreateService<DerivedDoubleWrittenAsyncViewModel>();
        var param = new DispatchParam(9);

        var result = await svc.NavigateToAsync<DerivedDoubleWrittenAsyncViewModel, DispatchParam>(param);

        Assert.True(result);
        var vm = (DerivedDoubleWrittenAsyncViewModel)svc.GetCurrentViewModel()!;
        Assert.Same(param, vm.TypedReceived);
        Assert.Equal(0, vm.UntypedCallCount);
    }

}
