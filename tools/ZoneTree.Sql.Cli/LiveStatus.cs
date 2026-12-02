using System.Diagnostics;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// A status line that redraws on the terminal while work runs: a spinner with a
/// description. It appears only after a delay, so quick work shows nothing, and it erases
/// itself when stopped. Writers on other threads lock the output first.
/// </summary>
sealed class LiveStatus : IDisposable
{
  readonly TextWriter output;

  readonly Theme theme;

  readonly Glyphs glyphs;

  readonly Func<TimeSpan, string> describe;

  readonly ManualResetEventSlim stop = new();

  readonly Thread thread;

  readonly Stopwatch watch = Stopwatch.StartNew();

  readonly int delay;

  bool shown;

  bool stopped;

  LiveStatus(TextWriter output, Theme theme, Glyphs glyphs, Func<TimeSpan, string> describe, int delay, bool enabled)
  {
    this.output = output;
    this.theme = theme;
    this.glyphs = glyphs;
    this.describe = describe;
    this.delay = delay;
    if (!enabled)
    {
      stopped = true;
      return;
    }
    thread = new Thread(Run) { IsBackground = true, Name = "ztsql status" };
    thread.Start();
  }

  /// <summary>Starts a status line; a disabled one does nothing, so callers need not check.</summary>
  public static LiveStatus Start(TextWriter output, Theme theme, Glyphs glyphs, bool enabled, Func<TimeSpan, string> describe, int delay = 300) =>
      new(output, theme, glyphs, describe, delay, enabled);

  public TimeSpan Elapsed => watch.Elapsed;

  public bool IsRunning => !stopped;

  void Run()
  {
    if (stop.Wait(delay))
      return;
    var frame = 0;
    do
    {
      // The description carries its own styles and fits the terminal: short, single-line text.
      var text = describe(watch.Elapsed);
      var spinner = glyphs.Spinner[frame++ % glyphs.Spinner.Length];
      lock (output)
      {
        if (stop.IsSet)
          break;
        output.Write((shown ? "\r" : "\r\u001b[?25l") + theme.Paint(theme.Accent, spinner) + " " + text + "\u001b[K");
        output.Flush();
        shown = true;
      }
    }
    while (!stop.Wait(80));
  }

  /// <summary>Stops the status line and erases it. Safe to call more than once.</summary>
  public void Stop()
  {
    if (stopped)
      return;
    stopped = true;
    stop.Set();
    thread?.Join();
    if (shown)
    {
      lock (output)
      {
        output.Write("\r\u001b[K\u001b[?25h");
        output.Flush();
      }
    }
  }

  public void Dispose()
  {
    Stop();
    stop.Dispose();
  }

  /// <summary>A progress bar: done of total, in a given number of columns.</summary>
  public static string Bar(double fraction, int width, Glyphs glyphs, Theme theme)
  {
    fraction = Math.Clamp(fraction, 0, 1);
    var full = (int)Math.Round(fraction * width);
    return theme.Paint(theme.Accent, string.Concat(Enumerable.Repeat(glyphs.ProgressFull, full))) +
        theme.Paint(theme.Muted, string.Concat(Enumerable.Repeat(glyphs.ProgressEmpty, width - full)));
  }
}
