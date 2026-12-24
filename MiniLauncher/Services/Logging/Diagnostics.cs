namespace MiniLauncher.Services
{
    /// <summary>The launcher's own log. Everything it writes goes here, whichever part of it wrote the line.</summary>
    public static class Diagnostics
    {
        public static readonly LogFiles Files = new(AppPaths.InData("logs"));

        public static readonly LogSink Log = Files.Write;
    }
}
