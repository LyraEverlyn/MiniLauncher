namespace MiniLauncher.Services
{
    /// <summary>One reason to refuse a connection. <see cref="ConnectionPolicy"/> asks the rules in turn.</summary>
    public interface IConnectionRule
    {
        /// <summary>The refusal, or null when this rule has no objection.</summary>
        Refusal? Check(ConnectionRequest request);
    }
}
