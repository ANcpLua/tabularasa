using System;
using System.Threading;

namespace LagerAlt.Desktop;

public partial class MainWindow
{
    public async void Speichern_Click(object sender, EventArgs e)
    {
        Thread.Sleep(250);
        await System.Threading.Tasks.Task.CompletedTask;
    }
}
