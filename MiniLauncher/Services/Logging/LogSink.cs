namespace MiniLauncher.Services
{
    /// <summary>Where a part of the launcher writes its log lines.</summary>
    public delegate void LogSink(LogKind kind, string message);

    public static class LogSinkExtensions
    {
        /// <inheritdoc cref="LogKind.Protection"/>
        public static void Info(this LogSink log, string message) => log(LogKind.Protection, message);

        /// <inheritdoc cref="LogKind.Network"/>
        public static void Network(this LogSink log, string message) => log(LogKind.Network, message);

        /// <inheritdoc cref="LogKind.Warning"/>
        public static void Warn(this LogSink log, string message) => log(LogKind.Warning, message);

        /// <inheritdoc cref="LogKind.Attack"/>
        public static void Attack(this LogSink log, string message) => log(LogKind.Attack, message);
    }
}
