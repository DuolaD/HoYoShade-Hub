using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;

namespace HoYoShadeHub.Models;

public partial class DownloadServerItem : ObservableObject
{
    [ObservableProperty]
    private string name;

    [ObservableProperty]
    private string latencyText = "";

    [ObservableProperty]
    private Brush latencyColor;

    public int ServerIndex { get; set; }


    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        // Latency tests may end after the window closed; updating the list's bindings then crashes the process.
        if (!App.IsExiting)
        {
            base.OnPropertyChanged(e);
        }
    }
}
