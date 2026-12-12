using System.Globalization;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Runs the administration statements through the session's host (<see cref="ZoneTreeSqlSession.Administration"/>):
/// refuses them in a transaction, calls the host's method with the statement's arguments, and makes the one row of
/// BACKUP DATABASE and SHUTDOWN. A parameter in place of a literal value takes its bound value, which must be what
/// the literal would be: TEXT for PASSWORD and TO, an INTEGER from 0 for KILL SESSION, seconds for WITH TIMEOUT.
/// </summary>
internal static class AdministrationStatements
{
  /// <summary>The longest SHUTDOWN WITH TIMEOUT, in seconds: int.MaxValue milliseconds, the range of a busy timeout.</summary>
  public const double MaxShutdownSeconds = int.MaxValue / 1000.0;

  public static readonly string ShutdownTimeoutRange =
      $"SHUTDOWN WITH TIMEOUT takes seconds, from 0 to {MaxShutdownSeconds.ToString(CultureInfo.InvariantCulture)}";

  /// <summary>SHUTDOWN's seconds as a timeout, to the millisecond; false out of range, NaN included.</summary>
  public static bool TryShutdownTimeout(double seconds, out TimeSpan timeout)
  {
    timeout = default;
    if (!(seconds >= 0 && seconds <= MaxShutdownSeconds))
      return false;
    timeout = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
    return true;
  }

  /// <summary>
  /// Runs a statement. Its token is cancelled by the session's interrupt, by the async method's token, or once the
  /// timeout passes, and the statement then fails as any stopped statement does. Returns the result's columns and
  /// rows, both null for a statement without a row.
  /// </summary>
  /// <param name="session">The session the statement runs in.</param>
  /// <param name="statement">The statement.</param>
  /// <param name="parameters">The statement's bound values, by parameter number less one.</param>
  /// <param name="interrupt">The session's interrupt for the execution.</param>
  /// <param name="caller">The token of the async method running the statement, or none.</param>
  /// <param name="timeout">The statement's timeout; zero for none.</param>
  public static async ValueTask<(List<OutputColumn> Columns, ColumnStore Rows)> RunAsync(ZoneTreeSqlSession session, AdministrationStatement statement,
      SqlValue[] parameters, CancellationToken interrupt, CancellationToken caller, TimeSpan timeout)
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
      return await RunAsync(host, statement, parameters, stop.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
      throw interrupt.IsCancellationRequested || caller.IsCancellationRequested ? ZoneTreeSqlException.Interrupted() : ZoneTreeSqlException.TimedOut(timeout);
    }
  }

  static async ValueTask<(List<OutputColumn>, ColumnStore)> RunAsync(IZoneTreeSqlAdministration host, AdministrationStatement statement,
      SqlValue[] parameters, CancellationToken cancellationToken)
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
          var backup = s.BackupParameter == null ? s.Backup : Text(s.BackupParameter, parameters, "BACKUP DATABASE ... TO");
          var location = await host.BackupDatabaseAsync(s.Name, backup, s.SingleFile, cancellationToken).ConfigureAwait(false);
          return Row("location", location == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(location));
        }
      case CreateUserStatement s:
        await host.CreateUserAsync(s.Name, Password(s.Password, s.PasswordParameter, parameters), s.Admin, cancellationToken).ConfigureAwait(false);
        break;
      case AlterUserStatement { Action: AlterUserAction.Password or AlterUserAction.Certificate } s:
        await host.AlterUserLoginAsync(s.Name, Password(s.Password, s.PasswordParameter, parameters), cancellationToken).ConfigureAwait(false);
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
        await host.KillSessionAsync(s.SessionParameter == null ? s.Session : SessionId(s.SessionParameter, parameters), cancellationToken).ConfigureAwait(false);
        break;
      case ShutdownStatement s:
        {
          var timeout = s.TimeoutParameter == null ? s.Timeout : ShutdownTimeout(s.TimeoutParameter, parameters);
          return Row("interrupted", SqlValue.Integer(await host.ShutdownAsync(timeout, cancellationToken).ConfigureAwait(false)));
        }
      default:
        throw new InvalidOperationException($"unknown administration statement {statement.GetType().Name}");
    }
    return default;
  }

  /// <summary>PASSWORD's string, from the literal or the parameter; null for WITH CERTIFICATE.</summary>
  static string Password(LiteralExpr literal, ParameterExpr parameter, SqlValue[] parameters) =>
      parameter != null ? Text(parameter, parameters, "PASSWORD") : literal?.Text;

  /// <summary>A parameter's TEXT value. The message names the type, never the value: it may be a secret.</summary>
  static string Text(ParameterExpr parameter, SqlValue[] parameters, string clause)
  {
    var value = parameters[parameter.Index - 1];
    if (value.IsNull || value.Type != SqlType.Text)
      throw ZoneTreeSqlException.Error($"{clause} takes a TEXT value: {Named(parameter)} is {(value.IsNull ? "NULL" : value.Type.DeclaredName())}");
    return value.TextValue;
  }

  static long SessionId(ParameterExpr parameter, SqlValue[] parameters)
  {
    var value = parameters[parameter.Index - 1];
    if (value.IsNull || value.Type != SqlType.Integer || value.Int64 < 0)
      throw ZoneTreeSqlException.Error($"KILL SESSION takes a session's id, an integer from 0: {Named(parameter)} is {Described(value)}");
    return value.Int64;
  }

  static TimeSpan ShutdownTimeout(ParameterExpr parameter, SqlValue[] parameters)
  {
    var value = parameters[parameter.Index - 1];
    double seconds;
    if (!value.IsNull && value.Type == SqlType.Integer)
      seconds = value.Int64;
    else if (!value.IsNull && value.Type == SqlType.Real)
      seconds = value.Double;
    else
      seconds = double.NaN;
    if (!TryShutdownTimeout(seconds, out var timeout))
      throw ZoneTreeSqlException.Error($"{ShutdownTimeoutRange}: {Named(parameter)} is {Described(value)}");
    return timeout;
  }

  /// <summary>A parameter as the statement writes it: its name, or ?NNN.</summary>
  static string Named(ParameterExpr parameter) => parameter.Name ?? "?" + parameter.Index.ToString(CultureInfo.InvariantCulture);

  /// <summary>A number for its value; any other value by its type.</summary>
  static string Described(in SqlValue value) =>
      value.IsNull ? "NULL"
      : value.Type == SqlType.Integer ? value.Int64.ToString(CultureInfo.InvariantCulture)
      : value.Type == SqlType.Real ? value.Double.ToString("R", CultureInfo.InvariantCulture)
      : value.Type.DeclaredName();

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
