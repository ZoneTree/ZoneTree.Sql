using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Parsing;

/// <summary>The administration statements: what each parses to, and the errors of what does not parse.</summary>
public sealed class AdministrationParserTests
{
  [Test]
  public void CreateAndDropDatabase()
  {
    var create = P.One<CreateDatabaseStatement>("CREATE DATABASE shop");
    Assert.That(create.Name, Is.EqualTo("shop"));
    Assert.That(create.IfNotExists, Is.False);
    Assert.That(create.SingleFile, Is.False);

    create = P.One<CreateDatabaseStatement>("create database if not exists \"my-shop\" single file");
    Assert.That(create.Name, Is.EqualTo("my-shop"));
    Assert.That(create.IfNotExists, Is.True);
    Assert.That(create.SingleFile, Is.True);

    var drop = P.One<DropDatabaseStatement>("DROP DATABASE [Shop]");
    Assert.That(drop.Name, Is.EqualTo("Shop"));
    Assert.That(drop.IfExists, Is.False);
    Assert.That(P.One<DropDatabaseStatement>("DROP DATABASE IF EXISTS shop").IfExists, Is.True);

    Assert.That(P.Fails("CREATE DATABASE").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("CREATE DATABASE 'shop'").Message, Does.Contain("near \"'shop'\""));
    Assert.That(P.Fails("CREATE DATABASE shop SINGLE").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("CREATE DATABASE shop DIRECTORY").Message, Does.Contain("near \"DIRECTORY\""));
    Assert.That(P.Fails("CREATE TEMP DATABASE shop").Message, Does.Contain("near \"DATABASE\""));
    Assert.That(P.Fails("DROP DATABASE IF shop").Message, Does.Contain("near \"shop\""));
  }

  [Test]
  public void AlterDatabase()
  {
    var alter = P.One<AlterDatabaseStatement>("ALTER DATABASE shop SET OFFLINE");
    Assert.That(alter.Name, Is.EqualTo("shop"));
    Assert.That(alter.Offline, Is.True);
    alter = P.One<AlterDatabaseStatement>("alter database \"my-shop\" set online");
    Assert.That(alter.Name, Is.EqualTo("my-shop"));
    Assert.That(alter.Offline, Is.False);
    Assert.That(P.One<AlterDatabaseStatement>("ALTER DATABASE offline SET OFFLINE").Name, Is.EqualTo("offline"), "OFFLINE stays a name elsewhere.");

    Assert.That(P.Fails("ALTER DATABASE shop").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("ALTER DATABASE shop SET").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("ALTER DATABASE shop OFFLINE").Message, Does.Contain("near \"OFFLINE\""));
    Assert.That(P.Fails("ALTER DATABASE shop SET READONLY").Message, Does.Contain("near \"READONLY\""));
    Assert.That(P.Fails("ALTER DATABASE 'shop' SET OFFLINE").Message, Does.Contain("near \"'shop'\""));
  }

  [Test]
  public void BackupDatabase()
  {
    var backup = P.One<BackupDatabaseStatement>("BACKUP DATABASE shop");
    Assert.That(backup.Name, Is.EqualTo("shop"));
    Assert.That(backup.Backup, Is.Null);
    Assert.That(backup.SingleFile, Is.Null);

    backup = P.One<BackupDatabaseStatement>("BACKUP DATABASE shop TO 'night''ly'");
    Assert.That(backup.Backup, Is.EqualTo("night'ly"));
    Assert.That(backup.SingleFile, Is.Null);
    Assert.That(P.One<BackupDatabaseStatement>("backup database shop to 'nightly' as single file").SingleFile, Is.True);
    Assert.That(P.One<BackupDatabaseStatement>("BACKUP DATABASE shop AS DIRECTORY").SingleFile, Is.False);

    Assert.That(P.Fails("BACKUP shop").Message, Does.Contain("near \"shop\""));
    Assert.That(P.Fails("BACKUP DATABASE shop TO nightly").Message, Does.Contain("near \"nightly\""));
    Assert.That(P.Fails("BACKUP DATABASE shop AS FILE").Message, Does.Contain("near \"FILE\""));
    Assert.That(P.Fails("BACKUP DATABASE shop AS DIRECTORY TO 'x'").Message, Does.Contain("near \"TO\""));
  }

  [Test]
  public void CreateAlterAndDropUser()
  {
    var create = P.One<CreateUserStatement>("CREATE USER ada PASSWORD 'SCRAM-SHA-256$4096:c2FsdA==$a:b'");
    Assert.That(create.Name, Is.EqualTo("ada"));
    Assert.That(create.Password.Text, Is.EqualTo("SCRAM-SHA-256$4096:c2FsdA==$a:b"));
    Assert.That((create.Password.Start, create.Password.End), Is.EqualTo((25, 58)), "The literal's span, quotes included.");
    Assert.That(create.Admin, Is.False);

    create = P.One<CreateUserStatement>("CREATE USER \"App Server\" WITH CERTIFICATE ADMIN");
    Assert.That(create.Name, Is.EqualTo("App Server"));
    Assert.That(create.Password, Is.Null);
    Assert.That(create.Admin, Is.True);
    Assert.That(P.One<CreateUserStatement>("create user Ada password 'v' admin").Name, Is.EqualTo("Ada"), "Names keep their case.");

    var alter = P.One<AlterUserStatement>("ALTER USER ada PASSWORD 'v2'");
    Assert.That(alter.Action, Is.EqualTo(AlterUserAction.Password));
    Assert.That(alter.Password.Text, Is.EqualTo("v2"));
    Assert.That(P.One<AlterUserStatement>("ALTER USER app WITH CERTIFICATE").Action, Is.EqualTo(AlterUserAction.Certificate));
    Assert.That(P.One<AlterUserStatement>("ALTER USER ada ADMIN").Action, Is.EqualTo(AlterUserAction.Admin));
    alter = P.One<AlterUserStatement>("alter user ada noadmin");
    Assert.That(alter.Action, Is.EqualTo(AlterUserAction.NoAdmin));
    Assert.That(alter.Password, Is.Null);

    var drop = P.One<DropUserStatement>("DROP USER ada");
    Assert.That(drop.Name, Is.EqualTo("ada"));
    Assert.That(drop.IfExists, Is.False);
    Assert.That(P.One<DropUserStatement>("DROP USER IF EXISTS ada").IfExists, Is.True);

    Assert.That(P.Fails("CREATE USER ada").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("CREATE USER ada PASSWORD secret").Message, Does.Contain("near \"secret\""));
    Assert.That(P.Fails("CREATE USER ada WITH PASSWORD 'v'").Message, Does.Contain("near \"PASSWORD\""));
    Assert.That(P.Fails("CREATE USER ada NOADMIN").Message, Does.Contain("near \"NOADMIN\""));
    Assert.That(P.Fails("CREATE USER ada PASSWORD 'v' NOADMIN").Message, Does.Contain("near \"NOADMIN\""));
    Assert.That(P.Fails("ALTER USER ada").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("ALTER USER ada PASSWORD 'v' ADMIN").Message, Does.Contain("near \"ADMIN\""), "One change at a time.");
    Assert.That(P.Fails("ALTER USER ada RENAME TO bob").Message, Does.Contain("near \"RENAME\""));
    Assert.That(P.Fails("DROP USER").Message, Does.Contain("incomplete input"));
  }

  [Test]
  public void GrantAndRevoke()
  {
    var grant = P.One<GrantStatement>("GRANT READ ON DATABASE shop TO ada");
    Assert.That(grant.Role, Is.EqualTo(ZoneTreeSqlDatabaseRole.Read));
    Assert.That(grant.Database, Is.EqualTo("shop"));
    Assert.That(grant.User, Is.EqualTo("ada"));
    Assert.That(P.One<GrantStatement>("grant write on database shop to ada").Role, Is.EqualTo(ZoneTreeSqlDatabaseRole.Write));
    grant = P.One<GrantStatement>("GRANT OWNER ON ALL DATABASES TO \"ada smith\"");
    Assert.That(grant.Role, Is.EqualTo(ZoneTreeSqlDatabaseRole.Owner));
    Assert.That(grant.Database, Is.Null);
    Assert.That(grant.User, Is.EqualTo("ada smith"));
    Assert.That(P.One<GrantStatement>("GRANT READ ON DATABASE \"all\" TO ada").Database, Is.EqualTo("all"));

    var revoke = P.One<RevokeStatement>("REVOKE ON DATABASE shop FROM ada");
    Assert.That(revoke.Database, Is.EqualTo("shop"));
    Assert.That(revoke.User, Is.EqualTo("ada"));
    Assert.That(P.One<RevokeStatement>("revoke on all databases from ada").Database, Is.Null);

    Assert.That(P.Fails("GRANT ON DATABASE shop TO ada").Message, Does.Contain("near \"ON\""));
    Assert.That(P.Fails("GRANT ADMIN ON DATABASE shop TO ada").Message, Does.Contain("near \"ADMIN\""));
    Assert.That(P.Fails("GRANT READ ON shop TO ada").Message, Does.Contain("near \"shop\""));
    Assert.That(P.Fails("GRANT READ ON ALL DATABASE TO ada").Message, Does.Contain("near \"DATABASE\""));
    Assert.That(P.Fails("GRANT READ ON DATABASE all TO ada").Message, Does.Contain("near \"all\""));
    Assert.That(P.Fails("GRANT READ ON DATABASE shop FROM ada").Message, Does.Contain("near \"FROM\""));
    Assert.That(P.Fails("REVOKE READ ON DATABASE shop FROM ada").Message, Does.Contain("near \"READ\""));
    Assert.That(P.Fails("REVOKE ON DATABASE shop TO ada").Message, Does.Contain("near \"TO\""));
  }

  [Test]
  public void KillSessionAndShutdown()
  {
    Assert.That(P.One<KillSessionStatement>("KILL SESSION 42").Session, Is.EqualTo(42));
    Assert.That(P.One<KillSessionStatement>("kill session 0x10").Session, Is.EqualTo(16));
    Assert.That(P.One<KillSessionStatement>("KILL 42").Session, Is.EqualTo(42));
    Assert.That(P.One<KillSessionStatement>("kill 0").Session, Is.EqualTo(0));
    Assert.That(P.One<ShutdownStatement>("SHUTDOWN").Timeout, Is.Null);
    Assert.That(P.One<ShutdownStatement>("SHUTDOWN WITH TIMEOUT 30").Timeout, Is.EqualTo(TimeSpan.FromSeconds(30)));
    Assert.That(P.One<ShutdownStatement>("shutdown with timeout 0.25").Timeout, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
    Assert.That(P.One<ShutdownStatement>("SHUTDOWN WITH TIMEOUT 0").Timeout, Is.EqualTo(TimeSpan.Zero));
    Assert.That(P.One<ShutdownStatement>("SHUTDOWN WITH TIMEOUT 2147483.647").Timeout, Is.EqualTo(TimeSpan.FromMilliseconds(int.MaxValue)));

    Assert.That(P.Fails("KILL").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("KILL SESSION").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("KILL -1").Message, Does.Contain("near \"-\""));
    Assert.That(P.Fails("KILL 'x'").Message, Does.Contain("near \"'x'\""));
    Assert.That(P.Fails("KILL SESSION SESSION 1").Message, Does.Contain("near \"SESSION\""));
    Assert.That(P.Fails("KILL QUERY 1").Message, Does.Contain("near \"QUERY\""));
    Assert.That(P.Fails("KILL 99999999999999999999").Message, Does.StartWith("KILL SESSION takes a session's id"));
    Assert.That(P.Fails("KILL SESSION -1").Message, Does.Contain("near \"-\""));
    Assert.That(P.Fails("KILL SESSION 1.5").Message, Does.Contain("near \"1.5\""));
    Assert.That(P.Fails("KILL SESSION 'x'").Message, Does.Contain("near \"'x'\""));
    Assert.That(P.Fails("KILL SESSION 99999999999999999999").Message, Does.StartWith("KILL SESSION takes a session's id"));
    Assert.That(P.Fails("KILL SESSION 0xffffffffffffffff").Message, Does.StartWith("KILL SESSION takes a session's id"));
    Assert.That(P.Fails("SHUTDOWN NOW").Message, Does.Contain("near \"NOW\""));
    Assert.That(P.Fails("SHUTDOWN WITH TIMEOUT").Message, Does.Contain("incomplete input"));
    Assert.That(P.Fails("SHUTDOWN WITH TIMEOUT -1").Message, Does.Contain("near \"-\""));
    Assert.That(P.Fails("SHUTDOWN WITH TIMEOUT '30'").Message, Does.Contain("near \"'30'\""));
    Assert.That(P.Fails("SHUTDOWN WITH TIMEOUT 2147483.648").Message, Does.StartWith("SHUTDOWN WITH TIMEOUT takes seconds, from 0 to 2147483.647"));
    Assert.That(P.Fails("SHUTDOWN WITH TIMEOUT 1e999").Message, Does.StartWith("SHUTDOWN WITH TIMEOUT takes seconds"));
    Assert.That(P.Fails("SHUTDOWN TIMEOUT 30").Message, Does.Contain("near \"TIMEOUT\""));
  }

  [Test]
  public void ParametersStandInForTheValues()
  {
    var create = P.One<CreateUserStatement>("CREATE USER ada PASSWORD ? ADMIN");
    Assert.That((create.Password, create.PasswordParameter.Index, create.Admin), Is.EqualTo(((LiteralExpr)null, 1, true)));
    var alter = P.One<AlterUserStatement>("ALTER USER ada PASSWORD :verifier");
    Assert.That((alter.Action, alter.Password, alter.PasswordParameter.Name), Is.EqualTo((AlterUserAction.Password, (LiteralExpr)null, ":verifier")));
    var backup = P.One<BackupDatabaseStatement>("BACKUP DATABASE shop TO @name AS SINGLE FILE");
    Assert.That(backup.Backup, Is.Null);
    Assert.That(backup.BackupParameter.Name, Is.EqualTo("@name"));
    Assert.That(backup.SingleFile, Is.True);
    var kill = P.One<KillSessionStatement>("KILL SESSION ?7");
    Assert.That((kill.Session, kill.SessionParameter.Index), Is.EqualTo((0L, 7)));
    Assert.That(P.One<KillSessionStatement>("KILL @id").SessionParameter.Name, Is.EqualTo("@id"));
    var shutdown = P.One<ShutdownStatement>("SHUTDOWN WITH TIMEOUT $seconds");
    Assert.That(shutdown.Timeout, Is.Null);
    Assert.That(shutdown.TimeoutParameter.Name, Is.EqualTo("$seconds"));
    // The statement counts them as any statement does.
    Assert.That(P.One<CreateUserStatement>("CREATE USER ada PASSWORD ?3").Parameters.Single().Index, Is.EqualTo(3));
    // Names stay identifiers, never parameters.
    Assert.That(P.Fails("KILL SESSION ? ?").Message, Does.Contain("near \"?\""));
    Assert.That(P.Fails("CREATE USER ? PASSWORD 'v'").Message, Does.Contain("near \"?\""));
  }

  [Test]
  public void ExplainRefusesWhatHasNoPlan()
  {
    Assert.That(P.Fails("EXPLAIN CREATE DATABASE shop").Message,
        Is.EqualTo("EXPLAIN shows the plan of a query, an INSERT, an UPDATE or a DELETE: CREATE has none (line 1, column 9)"));
    Assert.That(P.Fails("explain query plan drop table t").Message, Does.Contain("DROP has none"));
    Assert.That(P.Fails("EXPLAIN SHUTDOWN").Message, Does.Contain("SHUTDOWN has none"));
    Assert.That(P.Fails("EXPLAIN PRAGMA journal_mode").Message, Does.Contain("PRAGMA has none"));
    Assert.That(P.One<ExplainStatement>("EXPLAIN WITH c AS (SELECT 1) SELECT * FROM c").Statement, Is.InstanceOf<SelectStatement>());
    Assert.That(P.One<ExplainStatement>("EXPLAIN QUERY PLAN REPLACE INTO t VALUES (1)").Statement, Is.InstanceOf<InsertStatement>());
    Assert.That(P.One<ExplainStatement>("EXPLAIN ANALYZE DELETE FROM t").Statement, Is.InstanceOf<DeleteStatement>());
    Assert.That(P.One<ExplainStatement>("EXPLAIN UPDATE t SET x = 1").Statement, Is.InstanceOf<UpdateStatement>());
  }

  [Test]
  public void AdministrationStatementsFormScriptsWithOthers()
  {
    var statements = SqlParser.Parse("SELECT 1; CREATE DATABASE a; GRANT READ ON DATABASE a TO b; KILL SESSION 3; SHUTDOWN;");
    Assert.That(statements.Select(s => s.GetType().Name),
        Is.EqualTo(new[] { "SelectStatement", "CreateDatabaseStatement", "GrantStatement", "KillSessionStatement", "ShutdownStatement" }));
    Assert.That(statements.Skip(1).All(s => s is AdministrationStatement), Is.True);
    // Words that start no statement still fail as before, and the statements SQLite has parse as before.
    Assert.That(P.Fails("GRANTS ALL").Message, Does.Contain("near \"GRANTS\""));
    Assert.That(P.Fails("USER ada").Message, Does.Contain("near \"USER\""));
    Assert.That(P.One<DropStatement>("DROP TABLE IF EXISTS user").Name.Name, Is.EqualTo("user"));
    Assert.That(P.One<AlterTableStatement>("ALTER TABLE grant RENAME TO kill").NewName, Is.EqualTo("kill"));
    Assert.That(P.Fails("ALTER INDEX x RENAME TO y").Message, Does.Contain("near \"INDEX\""));
    Assert.That(P.Fails("CREATE VIRTUAL TABLE x USING y").Message, Does.Contain("near \"VIRTUAL\""));
  }
}
