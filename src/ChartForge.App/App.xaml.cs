namespace ChartForge.App;

public partial class App : System.Windows.Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            System.Windows.MessageBox.Show(e.Exception.Message, "Chart Forge error");
            e.Handled = true;
        };
    }
}
