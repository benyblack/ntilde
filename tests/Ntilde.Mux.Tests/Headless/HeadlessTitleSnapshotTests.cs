using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;
using Ntilde.VT;

namespace Ntilde.Mux.Tests.Headless;

/// <summary>
/// A snapshot tells a client what only a parser of the whole stream knows about the title: whether it asked for one at all,
/// which the parser's window title cannot say (it is empty both for no request and for an explicitly empty one).
/// </summary>
public sealed class HeadlessTitleSnapshotTests
{
    private static (HeadlessTerminalSession Mux, ScriptedTerminalSession Fake) NewSession()
    {
        var fake = new ScriptedTerminalSession(new TerminalSessionRequest("scripted", string.Empty, string.Empty, 80, 24, null, false, null));
        var mux = new HeadlessTerminalSession(Guid.NewGuid(), fake, new HeadlessSessionOptions
        {
            Command = "scripted",
            Title = "t",
            Cols = 80,
            Rows = 24,
            ForceConPtyFiltering = false,
        });
        return (mux, fake);
    }

    private static async Task<TerminalStateSnapshot> SnapshotAfterAsync(HeadlessTerminalSession mux, ScriptedTerminalSession fake, string output)
    {
        fake.Emit(output);
        await mux.FlushAsync();
        return await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
    }

    [Fact]
    public async Task The_snapshot_says_whether_a_title_was_ever_requested_even_an_empty_one()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            Assert.Equal(false, (await SnapshotAfterAsync(mux, fake, "plain output\r\n")).TitleRequested);
            Assert.Equal(true, (await SnapshotAfterAsync(mux, fake, "\u001b]2;\u0007")).TitleRequested);
        }
    }
}
