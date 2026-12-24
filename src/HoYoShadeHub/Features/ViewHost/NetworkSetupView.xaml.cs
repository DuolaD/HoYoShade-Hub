using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using HoYoShadeHub.Features.Setting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;
using System.Threading.Tasks;


namespace HoYoShadeHub.Features.ViewHost;

/// <summary>
/// First setup only, before anything is downloaded: offers DoH + ECH, selected by default, when the network check
/// found a problem, or says that nothing helps on this network. Waits for the check if it still runs, and moves on by
/// itself if there is nothing to show.
/// </summary>
[INotifyPropertyChanged]
public sealed partial class NetworkSetupView : UserControl
{

    private DohProvider _provider;

    private bool _finished;


    public NetworkSetupView()
    {
        this.InitializeComponent();
    }


    public bool IsChecking { get; set => SetProperty(ref field, value); } = true;


    /// <summary>DoH + ECH works here: the user chooses whether to use it.</summary>
    public bool IsOffer { get; set => SetProperty(ref field, value); }


    /// <summary>No working alternative was found: the user can check again or go on.</summary>
    public bool IsUnresolved { get; set => SetProperty(ref field, value); }


    /// <summary>Names the provider that will be used, and says so if it is chosen automatically.</summary>
    public string? ProviderText { get; set => SetProperty(ref field, value); }


    private async void Grid_Loaded(object sender, RoutedEventArgs e)
    {
        if (IsChecking)
        {
            await ShowResultAsync(NetworkCheckService.GetResultAsync());
        }
    }


    private async Task ShowResultAsync(Task<NetworkInterferenceResult> check)
    {
        var result = await check;
        if (_finished || App.IsExiting)
        {
            return;
        }
        if (result.Provider is { } provider)
        {
            _provider = provider;
            // Same rule as AppConfig.KeepDohEch: a chosen provider that does not work here is replaced by Auto.
            bool isAuto = AppConfig.DohAutoSelect || AppConfig.DohProvider != provider;
            ProviderText = string.Format(CultureInfo.CurrentCulture,
                                         isAuto ? Lang.NetworkCheck_SetupProviderAutoFormat : Lang.NetworkCheck_SetupProviderFormat,
                                         DohAutoProviderItem.GetProviderName(provider));
            IsOffer = true;
            IsChecking = false;
        }
        else if (result.Action is NetworkInterferenceAction.Unresolved)
        {
            IsUnresolved = true;
            IsChecking = false;
        }
        else
        {
            Finish();
        }
    }


    private void Button_Next_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            return;
        }
        if (RadioButton_Enable.IsChecked is true)
        {
            NetworkCheckService.Enable(_provider);
        }
        else
        {
            NetworkCheckService.Decline();
        }
        Finish();
    }


    private async void Button_Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (_finished || IsChecking)
        {
            return;
        }
        IsUnresolved = false;
        IsChecking = true;
        await ShowResultAsync(NetworkCheckService.RecheckAsync());
    }


    private void Button_ContinueAnyway_Click(object sender, RoutedEventArgs e)
    {
        if (!_finished)
        {
            Finish();
        }
    }


    private void Button_Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            return;
        }
        Finish();
        NetworkCheckService.ContinueInBackground();
    }


    private void Finish()
    {
        _finished = true;
        WeakReferenceMessenger.Default.Send(new NavigateToQuickSetupPageMessage());
    }
}
