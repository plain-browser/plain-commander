namespace PlainCommander.Core.Network;

/// <summary>The server behind a network folder did not take a connection: the listing was not waited for.</summary>
public sealed class ServerOfflineException : IOException
{
    public ServerOfflineException()
    {
        Server = string.Empty;
    }

    public ServerOfflineException(string server)
        : base($"The server {server} is not answering.")
    {
        Server = server;
    }

    public ServerOfflineException(string message, Exception innerException)
        : base(message, innerException)
    {
        Server = string.Empty;
    }

    public string Server { get; }
}
