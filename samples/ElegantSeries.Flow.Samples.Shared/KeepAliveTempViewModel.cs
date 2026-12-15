using CommunityToolkit.Mvvm.Input;
using ElegantSeries.Flow.Mvvm;

namespace ElegantSeries.Flow.Samples.Shared;

/// <summary>
/// Q2 temp page: leaving the KeepAlive page and coming back via "Back".
/// </summary>
public sealed partial class KeepAliveTempViewModel : BaseViewModel
{
    [RelayCommand]
    private Task GoBackAsync() => base.GoBackAsync(RegionNames.Q2);
}
