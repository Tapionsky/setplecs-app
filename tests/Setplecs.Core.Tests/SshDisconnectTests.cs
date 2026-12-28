using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

[Trait("Category", "Lab")]
public sealed class SshDisconnectTests
{
    /// <summary>
    /// “Disconnect” in an open session ends as closed by the user. Previously, the reader thread saw the channel closed
    /// with the session still “Connected” (“The server closed the session”) and it then ended up as “Attempt canceled”.
    /// </summary>
    [Fact]
    public async Task UserDisconnect_IsClosedByUser_NotServerOrCancelled()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        for (var i = 0; i < 3; i++) // the race depended on timing: several times
        {
            env.Ui.Secrets.Enqueue(Lab.Password);
            await using var term = new SshTerminalSession(env.Connector, env.Target());
            Assert.True(await term.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{term.LastError}: {term.LastMessage}");
            Assert.Equal(SessionState.Connected, term.State);
            var events = new List<(SessionState S, SessionError E)>();
            term.StateChanged += (_, s, e, _) => { lock (events) events.Add((s, e)); };

            await term.DisconnectAsync();
            await Task.Delay(300, TestContext.Current.CancellationToken); // margin for the reader thread

            Assert.True(term.State == SessionState.Disconnected, $"vuelta {i}: {term.State}/{term.LastError}: {term.LastMessage} · eventos {string.Join(", ", events)}");
            Assert.Equal(SessionError.ClosedByUser, term.LastError);
            lock (events)
            {
                Assert.Equal([(SessionState.Disconnected, SessionError.ClosedByUser)], events);
            }
        }
    }
}
