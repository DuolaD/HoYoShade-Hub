using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;


namespace HoYoShadeHub.Features.ViewHost;

/// <summary>
/// First setup only, before anything is downloaded: offers DoH + ECH, selected by default, when the network check
/// found a problem. Waits for the check if it still runs, and moves on by itself if there is nothing to offer.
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


    private async void Grid_Loaded(object sender, RoutedEventArgs e)
    {
        if (!IsChecking)
        {
            return;
        }

        var result = await NetworkCheckService.GetResultAsync();
        if (_finished || App.IsExiting)
        {
            return;
        }
        if (result.Provider is { } provider)
        {
            _provider = provider;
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
