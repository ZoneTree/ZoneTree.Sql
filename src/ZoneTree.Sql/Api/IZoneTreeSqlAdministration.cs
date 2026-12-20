namespace ZoneTree.Sql;

/// <summary>The role GRANT gives a user in a database.</summary>
public enum ZoneTreeSqlDatabaseRole
{
  /// <summary>READ: queries only.</summary>
  Read = 1,

  /// <summary>WRITE: queries, DML and DDL.</summary>
  Write = 2,

  /// <summary>OWNER: WRITE, and the settings of the whole database.</summary>
  Owner = 3,
}

/// <summary>
/// What a host does for the administration statements, which administer the server a session belongs to:
/// CREATE, ALTER, DROP and BACKUP DATABASE, CREATE, ALTER and DROP USER, GRANT, REVOKE, KILL SESSION and SHUTDOWN
/// (docs/differences.md). ZoneTree.Sql parses them and calls the method of each with its arguments; the host
/// authorizes the session, which it knows, and does the work. A server sets one on each session it opens
/// (<see cref="ZoneTreeSqlSession.Administration"/>). Without one, and for a method a host does not implement,
/// the statement fails with <see cref="ZoneTreeSqlErrorCode.Error"/>: not supported.
/// </summary>
/// <remarks>
/// The statements change no database of the session, so no transaction can undo them: in an explicit
/// transaction, or in the transaction of <see cref="ZoneTreeSqlSession.Execute{T}(Func{ZoneTreeSqlSession, T}, int)"/>, they fail before the host is
/// called. An async method of a statement awaits the host; a synchronous one waits for it. The token is the
/// statement's: <see cref="ZoneTreeSqlSession.Interrupt"/>, the statement's <see cref="ZoneTreeSqlStatement.Timeout"/>
/// and the token of the async method running it cancel it, and the statement then fails with
/// <see cref="ZoneTreeSqlErrorCode.Interrupt"/>. Names are as the statement writes them, unquoted; the host checks
/// them. A statement the host refuses fails with the host's exception.
/// </remarks>
public interface IZoneTreeSqlAdministration
{
  /// <summary>CREATE DATABASE [IF NOT EXISTS] name [SINGLE FILE].</summary>
  /// <param name="name">The database's name.</param>
  /// <param name="ifNotExists">IF NOT EXISTS: a database of the name is no error, and nothing is done.</param>
  /// <param name="singleFile">SINGLE FILE: one file instead of a directory.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask CreateDatabaseAsync(string name, bool ifNotExists, bool singleFile, CancellationToken cancellationToken) =>
      throw NotSupported("CREATE DATABASE");

  /// <summary>DROP DATABASE [IF EXISTS] name.</summary>
  /// <param name="name">The database's name.</param>
  /// <param name="ifExists">IF EXISTS: no database of the name is no error, and nothing is done.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask DropDatabaseAsync(string name, bool ifExists, CancellationToken cancellationToken) =>
      throw NotSupported("DROP DATABASE");

  /// <summary>ALTER DATABASE name SET OFFLINE, or ALTER DATABASE name SET ONLINE.</summary>
  /// <param name="name">The database's name.</param>
  /// <param name="isOffline">True for SET OFFLINE, false for SET ONLINE.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask AlterDatabaseOfflineAsync(string name, bool isOffline, CancellationToken cancellationToken) =>
      throw NotSupported("ALTER DATABASE");

  /// <summary>
  /// BACKUP DATABASE name [TO 'backup'] [AS SINGLE FILE | AS DIRECTORY]; returns where the backup is, the
  /// statement's one row.
  /// </summary>
  /// <param name="name">The database's name.</param>
  /// <param name="backup">TO 'backup', or null for a name the host makes.</param>
  /// <param name="singleFile">True for AS SINGLE FILE, false for AS DIRECTORY, null for neither.</param>
  /// <param name="cancellationToken">The statement's: a long backup stops when it is cancelled.</param>
  ValueTask<string> BackupDatabaseAsync(string name, string backup, bool? singleFile, CancellationToken cancellationToken) =>
      throw NotSupported("BACKUP DATABASE");

  /// <summary>CREATE USER name PASSWORD 'text' [ADMIN], or CREATE USER name WITH CERTIFICATE [ADMIN].</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="password">The PASSWORD string as written; null for WITH CERTIFICATE.</param>
  /// <param name="isAdmin">ADMIN.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask CreateUserAsync(string name, string password, bool isAdmin, CancellationToken cancellationToken) =>
      throw NotSupported("CREATE USER");

  /// <summary>ALTER USER name PASSWORD 'text', or ALTER USER name WITH CERTIFICATE.</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="password">The PASSWORD string as written; null for WITH CERTIFICATE.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask AlterUserLoginAsync(string name, string password, CancellationToken cancellationToken) =>
      throw NotSupported("ALTER USER");

  /// <summary>ALTER USER name ADMIN, or ALTER USER name NOADMIN.</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="isAdmin">True for ADMIN, false for NOADMIN.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask AlterUserAdminAsync(string name, bool isAdmin, CancellationToken cancellationToken) =>
      throw NotSupported("ALTER USER");

  /// <summary>DROP USER [IF EXISTS] name.</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="ifExists">IF EXISTS: no user of the name is no error, and nothing is done.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask DropUserAsync(string name, bool ifExists, CancellationToken cancellationToken) =>
      throw NotSupported("DROP USER");

  /// <summary>GRANT READ | WRITE | OWNER ON DATABASE name TO user, or ON ALL DATABASES.</summary>
  /// <param name="user">The user's name.</param>
  /// <param name="database">The database's name, or null for ALL DATABASES.</param>
  /// <param name="role">The role.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask GrantAsync(string user, string database, ZoneTreeSqlDatabaseRole role, CancellationToken cancellationToken) =>
      throw NotSupported("GRANT");

  /// <summary>REVOKE ON DATABASE name FROM user, or ON ALL DATABASES.</summary>
  /// <param name="user">The user's name.</param>
  /// <param name="database">The database's name, or null for ALL DATABASES.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask RevokeAsync(string user, string database, CancellationToken cancellationToken) =>
      throw NotSupported("REVOKE");

  /// <summary>KILL [SESSION] id.</summary>
  /// <param name="id">The session's id, as the host numbers sessions.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask KillSessionAsync(long id, CancellationToken cancellationToken) =>
      throw NotSupported("KILL SESSION");

  /// <summary>SHUTDOWN [WITH TIMEOUT seconds]; returns the sessions it interrupted, the statement's one row.</summary>
  /// <param name="timeout">WITH TIMEOUT, from 0 to <see cref="int.MaxValue"/> milliseconds; null for the host's own.</param>
  /// <param name="cancellationToken">The statement's.</param>
  ValueTask<long> ShutdownAsync(TimeSpan? timeout, CancellationToken cancellationToken) =>
      throw NotSupported("SHUTDOWN");

  /// <summary>The error of a statement no host runs.</summary>
  internal static ZoneTreeSqlException NotSupported(string statement) =>
      ZoneTreeSqlException.Error($"{statement} is not supported: it administers a server, and this session's host runs no such statement");
}
