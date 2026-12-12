using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Runs the administration statements through the session's host (<see cref="ZoneTreeSqlSession.Administration"/>):
/// refuses them in a transaction, calls the host's method with the statement's arguments, and makes the one row of
/// BACKUP DATABASE and SHUTDOWN.
/// </summary>
internal static class AdministrationStatements
{
  /// <summary>
  /// Runs a statement. Its token is cancelled by the session's interrupt, by the async method's token, or once the
  /// timeout passes, and the statement then fails as any stopped statement does. Returns the result's columns and
  /// rows, both null for a statement without a row.
  /// </summary>
  /// <param name="session">The session the statement runs in.</param>
  /// <param name="statement">The statement.</param>
  /// <param name="interrupt">The session's interrupt for the execution.</param>
  /// <param name="caller">The token of the async method running the statement, or none.</param>
  /// <param name="timeout">The statement's timeout; zero for none.</param>
  public static async ValueTask<(List<OutputColumn> Columns, ColumnStore Rows)> RunAsync(ZoneTreeSqlSession session, AdministrationStatement statement,
      CancellationToken interrupt, CancellationToken caller, TimeSpan timeout)
  {
    // No transaction can undo what the host does.
    if (session.InTransaction)
      throw ZoneTreeSqlException.Error($"{Name(statement)} cannot run inside a transaction");
    var host = session.Administration ?? throw IZoneTreeSqlAdministration.NotSupported(Name(statement));
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(interrupt, caller);
    // A timer takes up to uint.MaxValue - 1 milliseconds, about 49.7 days: a longer timeout never comes.
    if (timeout > TimeSpan.Zero && timeout.TotalMilliseconds < uint.MaxValue)
      stop.CancelAfter(timeout);
    try
    {
      return await RunAsync(host, statement, stop.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
      throw interrupt.IsCancellationRequested || caller.IsCancellationRequested ? ZoneTreeSqlException.Interrupted() : ZoneTreeSqlException.TimedOut(timeout);
    }
  }

  static async ValueTask<(List<OutputColumn>, ColumnStore)> RunAsync(IZoneTreeSqlAdministration host, AdministrationStatement statement,
      CancellationToken cancellationToken)
  {
    switch (statement)
    {
      case CreateDatabaseStatement s:
        await host.CreateDatabaseAsync(s.Name, s.IfNotExists, s.SingleFile, cancellationToken).ConfigureAwait(false);
        break;
      case DropDatabaseStatement s:
        await host.DropDatabaseAsync(s.Name, s.IfExists, cancellationToken).ConfigureAwait(false);
        break;
      case BackupDatabaseStatement s:
        {
          var location = await host.BackupDatabaseAsync(s.Name, s.Backup, s.SingleFile, cancellationToken).ConfigureAwait(false);
          return Row("location", location == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(location));
        }
      case CreateUserStatement s:
        await host.CreateUserAsync(s.Name, s.Password?.Text, s.Admin, cancellationToken).ConfigureAwait(false);
        break;
      case AlterUserStatement { Action: AlterUserAction.Password or AlterUserAction.Certificate } s:
        await host.AlterUserLoginAsync(s.Name, s.Password?.Text, cancellationToken).ConfigureAwait(false);
        break;
      case AlterUserStatement s:
        await host.AlterUserAdminAsync(s.Name, s.Action == AlterUserAction.Admin, cancellationToken).ConfigureAwait(false);
        break;
      case DropUserStatement s:
        await host.DropUserAsync(s.Name, s.IfExists, cancellationToken).ConfigureAwait(false);
        break;
      case GrantStatement s:
        await host.GrantAsync(s.User, s.Database, s.Role, cancellationToken).ConfigureAwait(false);
        break;
      case RevokeStatement s:
        await host.RevokeAsync(s.User, s.Database, cancellationToken).ConfigureAwait(false);
        break;
      case KillSessionStatement s:
        await host.KillSessionAsync(s.Session, cancellationToken).ConfigureAwait(false);
        break;
      case ShutdownStatement s:
        return Row("interrupted", SqlValue.Integer(await host.ShutdownAsync(s.Timeout, cancellationToken).ConfigureAwait(false)));
      default:
        throw new InvalidOperationException($"unknown administration statement {statement.GetType().Name}");
    }
    return default;
  }

  /// <summary>A result of one column and one row.</summary>
  static (List<OutputColumn>, ColumnStore) Row(string name, SqlValue value)
  {
    var store = new ColumnStore([value.Type], 1);
    store.Columns[0].Set(0, in value);
    store.Count = 1;
    return ([new OutputColumn(name, value.Type)], store);
  }

  /// <summary>The statement as its error messages name it.</summary>
  public static string Name(AdministrationStatement statement) => statement switch
  {
    CreateDatabaseStatement => "CREATE DATABASE",
    DropDatabaseStatement => "DROP DATABASE",
    BackupDatabaseStatement => "BACKUP DATABASE",
    CreateUserStatement => "CREATE USER",
    AlterUserStatement => "ALTER USER",
    DropUserStatement => "DROP USER",
    GrantStatement => "GRANT",
    RevokeStatement => "REVOKE",
    KillSessionStatement => "KILL SESSION",
    _ => "SHUTDOWN",
  };
}
