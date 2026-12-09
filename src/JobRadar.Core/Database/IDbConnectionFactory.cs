using System.Data.Common;

namespace JobRadar.Core.Database;

/// <summary>Opens connections to the JobRadar database. Replaceable in tests.</summary>
public interface IDbConnectionFactory
{
    /// <summary>Opens a new connection; the caller disposes it.</summary>
    Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken);
}
