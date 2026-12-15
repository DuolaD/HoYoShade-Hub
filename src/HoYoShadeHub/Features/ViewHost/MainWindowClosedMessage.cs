namespace HoYoShadeHub.Features.ViewHost;

/// <summary>
/// The main window is closing for good (not hidden to the tray) and the app exits. Sent while the UI still exists.
/// The process keeps running UI callbacks for a moment (database backup, exit), and a binding that updates a control
/// then crashes the process: views with work in progress must stop it and their bindings here.
/// </summary>
internal class MainWindowClosedMessage
{

}
