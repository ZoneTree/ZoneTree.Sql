  // Validate the entire script before starting. Never run a trailing write or
  // silently drop an empty result. Save only the most recent script layout.
  sealed class Script
  {
    static Script? last;
    readonly string sql;
    readonly int count;
    readonly int width;
#if !MAPPER_SERVER
    internal readonly (string Text, int[] Slots)[] Parts;
#endif

    Script(string sql)
    {
      this.sql = sql;
      var statements = SqlParser.Parse(sql);
      count = statements.Count;
#if !MAPPER_SERVER
      Parts = new (string, int[])[count];
#endif
      for (int i = 0; i < count; ++i)
      {
        if (statements[i] is not SelectStatement query)
          throw new ArgumentException("QueryMultiple accepts only SELECT or VALUES queries.", nameof(sql));
        foreach (var p in query.Parameters) width = Math.Max(width, p.Index);
#if !MAPPER_SERVER
        // A bare ? or a new name can have a different index when its query
        // is parsed alone. Make the script's slots explicit at parser offsets.
        var text = new global::System.Text.StringBuilder(query.End - query.Start);
        int start = query.Start;
        var slots = new int[query.Parameters.Count];
        for (int j = 0; j < slots.Length; ++j)
        {
          var p = query.Parameters[j];
          text.Append(sql, start, p.Start - start).Append('?').Append(p.Index);
          slots[j] = p.Index;
          start = p.End;
        }
        Parts[i] = (text.Append(sql, start, query.End - start).ToString(), slots);
#endif
      }
    }

    internal static Script For(string sql, int results, int arguments)
    {
      var layout = Volatile.Read(ref last);
      if (layout == null || layout.sql != sql)
      {
        layout = new Script(sql);
        Volatile.Write(ref last, layout);
      }
      if (layout.count != results || layout.width != arguments)
        throw new ArgumentException($"The script has {layout.count} queries and {layout.width} parameter slots. Received {results} result types and {arguments} values.");
      return layout;
    }
  }

  readonly struct Multiple
  {
#if MAPPER_SERVER
    readonly Command command;
#else
    readonly Session session;
    readonly Script layout;
    readonly SqlArg[] args;
#endif

    internal Multiple(Session session, string sql, int count, SqlArg[] args)
    {
#if MAPPER_SERVER
      Script.For(sql, count, args.Length);
      command = new Command(session, sql, args, script: true);
#else
      this.session = session;
      layout = Script.For(sql, count, args.Length);
      this.args = args;
#endif
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<List<T>> ReadAsync<T>(int index, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
#if MAPPER_SERVER
      var statement = command.Statement;
      if (!await statement.NextResultAsync(token).ConfigureAwait(false))
        throw new InvalidOperationException($"Missing result {index + 1}.");
      var rows = new List<T>();
      Projection<T>? reader = null;
      while (await statement.ReadResultAsync(token).ConfigureAwait(false))
      {
        reader ??= Cache<T>.Instance.Bind(statement);
        rows.Add(reader.Read(statement));
      }
      return rows;
#else
      var (text, slots) = layout.Parts[index];
      var reader = Cache<T>.Instance;
      var command = new Command(session, text);
      try
      {
        foreach (int slot in slots) Set(command.Statement, slot, args[slot - 1]);
      }
      catch
      {
        await command.CloseAsync().ConfigureAwait(false);
        throw;
      }
      return await reader.AllAsync(command, token).ConfigureAwait(false);
#endif
    }

    internal ValueTask CloseAsync()
    {
#if MAPPER_SERVER
      return command.CloseAsync();
#else
      return default;
#endif
    }
  }
