using MiniLauncher.Services;

namespace MiniLauncher
{
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // The elevated firewall helper is this same program, without a window.
            if (args.Length == 3 && args[0] == FirewallHelper.Argument && int.TryParse(args[2], out int launcherPid))
            {
                try { return FirewallHelper.Run(args[1], launcherPid); }
                catch (Exception ex) when (ex is System.IO.IOException or TimeoutException or FormatException) { return 4; }
            }

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
    }
}
