using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows.Threading;

using NUnit.Framework;

using NotePadClone.DocumentModel;
using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// Unit tests for render debounce and render-failure degradation.
///
/// Background: in v1.6.2 the Content setter synchronously re-parsed and re-rendered the whole
/// Markdown preview on every keystroke
/// (Document.cs `if (IsMarkdown &amp;&amp; _previewDocument is not null) RefreshPreview();`),
/// so the longer the file, the slower every keystroke - a measured multi-second freeze. This pins down:
/// - zero rendering while typing (only a 400ms debounce is scheduled);
/// - after 400ms idle, one render; more typing within that window restarts the countdown (coalesced, not queued);
/// - all rendering goes through the asynchronous batched pipeline (Document source must never call the synchronous full Render again);
/// - no Application (unit-test / windowless environment) must still not NRE;
/// - a render failure = clear the preview, write errors.log, lose no editor content, never throw.
/// </summary>
[TestFixture]
[Apartment(ApartmentState.STA)]
public class DocumentPreviewDebounceTests
{
    private string _dir = null!;
    private string _originalLogPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "debounce_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _originalLogPath = ErrorLog.Path;
        ErrorLog.Path = Path.Combine(_dir, "errors.log");
    }

    [TearDown]
    public void TearDown()
    {
        ErrorLog.Path = _originalLogPath;
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, true);
        }
        catch
        {
            // A failed temp-directory cleanup does not affect the test result.
        }
    }

    /// <summary>Creates a real .md file on disk (DocumentMetadata reads the file size; a missing file throws).</summary>
    private string TempMd(string name = "note.md")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    /// <summary>Fake render pipeline: counts calls only, never builds a FlowDocument (so no preview is attached).</summary>
    private static Func<FlowDocument, string, Action<double>, CancellationToken, Task> Counting(
        List<string> rendered, Action<int>? onCall = null)
        => (_, content, _, _) =>
        {
            rendered.Add(content);
            onCall?.Invoke(rendered.Count);
            return Task.CompletedTask;
        };

    // ===================== debounce =====================

    [Test]
    public void FiftyKeystrokes_NoRenderWhileTyping_SingleCoalescedRenderAfterIdle()
    {
        var rendered = new List<string>();
        var doc = new Document { RenderPipelineOverride = Counting(rendered) };

        doc.Metadata.FilePath = TempMd(); // .md -> first render (UpdateMarkdownState)
        Assert.That(rendered.Count, Is.EqualTo(1), "becoming .md should trigger one render");

        var delays = new List<TimeSpan>();
        var pending = new List<Action>();
        doc.DebounceScheduler = (delay, action) =>
        {
            delays.Add(delay);
            pending.Add(action);
        };

        for (var i = 0; i < 50; i++)
            doc.Content += "x";

        Assert.That(rendered.Count, Is.EqualTo(1), "no keystroke may trigger a render while typing (v1.6.2 rendered on every keystroke)");
        Assert.That(delays, Is.Not.Empty, "every input should schedule one debounce");
        Assert.That(delays, Has.All.EqualTo(TimeSpan.FromMilliseconds(Document.PreviewDebounceMs)),
            $"the debounce delay must be {Document.PreviewDebounceMs}ms");
        Assert.That(delays, Has.Count.EqualTo(50), "50 inputs -> 50 reschedules (under a real timer they overwrite each other = coalescing)");

        pending[^1](); // idle: the debounce fires

        Assert.That(rendered.Count, Is.EqualTo(2), "after idle only one render happens - the 50 keystrokes coalesce into a single round and are not queued");
        Assert.That(rendered[^1], Is.EqualTo(doc.Content), "the render must use the latest content");
    }

    [Test]
    public void RealTimer_NoRenderBeforeFourHundredMs_InterruptionRestartsCountdown()
    {
        var rendered = new List<string>();
        var doc = new Document { RenderPipelineOverride = Counting(rendered) };
        doc.Metadata.FilePath = TempMd();
        Assert.That(rendered.Count, Is.EqualTo(1));

        doc.Content += "x"; // schedule the debounce
        Pump(TimeSpan.FromMilliseconds(220));
        Assert.That(rendered.Count, Is.EqualTo(1), "must not render before 400ms");

        doc.Content += "y"; // interruption -> restart the countdown
        Pump(TimeSpan.FromMilliseconds(220));
        Assert.That(rendered.Count, Is.EqualTo(1), "the countdown restarts after an interruption and still has not elapsed");

        Pump(TimeSpan.FromMilliseconds(400));
        Assert.That(rendered.Count, Is.EqualTo(2), "400ms of idle triggers one render (coalesced into a single round)");
    }

    /// <summary>An unnamed new file (not .md, never previewed) must schedule no render at all while typing.</summary>
    [Test]
    public void UnnamedNewFileTyping_SchedulesNoRender()
    {
        var doc = new Document();
        var scheduled = 0;
        var rendered = new List<string>();
        doc.DebounceScheduler = (_, _) => scheduled++;
        doc.RenderPipelineOverride = Counting(rendered);

        doc.Content = "I typed a lot of text";
        doc.Content += "and some more";

        Assert.That(scheduled, Is.Zero, "an unnamed / non-Markdown document has no live preview to render");
        Assert.That(rendered, Is.Empty);
    }

    [Test]
    public void TypingWritesNothingBeyondContent_DirtyAndDisplayNameStillUpdate()
    {
        var doc = new Document { RenderPipelineOverride = Counting(new List<string>()) };
        doc.Metadata.FilePath = TempMd();

        doc.Content = "x";
        Assert.That(doc.IsDirty, Is.True);
        Assert.That(doc.DisplayName, Does.EndWith(" •"), "the title must carry the bullet marker");
    }

    // ===================== synchronous path must be gone + render cancellation =====================

    /// <summary>
    /// Source-level static guard (the same approach as the repo's existing XAML static guards):
    /// Document.cs must never call the synchronous full <c>MarkdownToFlowDocument.Render(</c> again -
    /// that is the entry point that froze the UI by building small files synchronously.
    /// </summary>
    [Test]
    public void DocumentSource_MustNotRenderSynchronouslyAgain()
    {
        var path = Path.Combine(RepoRoot(), "NotePadClone", "DocumentModel", "Document.cs");
        Assert.That(File.Exists(path), Is.True, $"could not find {path}");

        var lines = File.ReadAllLines(path)
            .Select((line, i) => (Text: line, Number: i + 1))
            .Where(l => l.Text.Contains("MarkdownToFlowDocument.Render(", StringComparison.Ordinal))
            .ToList();

        Assert.That(lines, Is.Empty,
            "Document.cs must not call the synchronous Render() again (the synchronous small-file path was removed); " +
            string.Join(" / ", lines.Select(l => $"L{l.Number}: {l.Text.Trim()}")));
    }

    [Test]
    public void TypingDuringRender_CancelsTheCurrentRoundImmediately()
    {
        CancellationToken? inFlight = null;
        var doc = new Document
        {
            RenderPipelineOverride = async (_, _, _, ct) =>
            {
                inFlight = ct;
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            },
        };

        doc.Metadata.FilePath = TempMd();
        Assert.That(inFlight.HasValue, Is.True, "a render round should already be in flight");
        Assert.That(inFlight!.Value.IsCancellationRequested, Is.False);

        doc.Content = "new text"; // new input during a render -> the old round is stale, cancel immediately

        Assert.That(inFlight.Value.IsCancellationRequested, Is.True,
            "new input during a render must cancel the current render immediately (no burning CPU on stale content)");
    }

    // ===================== render-failure degradation =====================

    [Test]
    public void RenderFailure_ClearsPreview_WritesErrorLog_NonFatalNotification_EditorContentPreserved_NoThrow()
    {
        var reported = new List<Exception>();
        void Handler(Exception ex) => reported.Add(ex);
        ErrorLog.Reported += Handler;

        try
        {
            var doc = new Document { Content = "not one character of this may be lost" };
            doc.RenderPipelineOverride = (_, _, _, _) => throw new InvalidOperationException("Injected render failure");

            Assert.DoesNotThrow(() => doc.Metadata.FilePath = TempMd("boom.md"),
                "a render failure must not escape (escaping = UI-thread fallback, or worse = the window disappears)");

            Assert.That(doc.PreviewDocument, Is.Null, "a render-class failure degrades by clearing the preview (no half-built state left)");
            Assert.That(doc.Content, Is.EqualTo("not one character of this may be lost"), "editor content must never be affected");
            Assert.That(doc.IsRenderBusy, Is.False, "the busy flag must not stick after degradation (otherwise the browse toggle would lock up)");

            Assert.That(File.Exists(ErrorLog.Path), Is.True, "errors.log must contain a record");
            Assert.That(File.ReadAllText(ErrorLog.Path), Does.Contain("Injected render failure"));
            Assert.That(reported, Has.Count.EqualTo(1), "there must be one non-fatal notification (the App shows a prompt on receipt)");
        }
        finally
        {
            ErrorLog.Reported -= Handler;
        }
    }

    [Test]
    public void RealRenderPipeline_NoApplicationStillRendersPreview_NoNre()
    {
        var doc = new Document { Content = "# Title\n\nParagraph [nested] content\n\n| A | B |\n|---|---|\n| 1 | 2 |" };
        doc.Metadata.FilePath = TempMd("real.md");

        Assert.That(doc.PreviewDocument, Is.Not.Null, "the pipeline must run even without an Application (unit-test environment)");
        Assert.That(doc.IsRenderBusy, Is.False);
    }

    // ===================== pathological input must not overflow the stack or hang =====================

    [Test]
    public void PathologicalMarkerSoup_NoStackOverflow_NoThrow()
    {
        var soup = new string('*', 2000) + new string('_', 2000) + "[a](b" + new string('`', 500)
                    + "[[[nested]]]" + new string('\\', 500) + new string('|', 500);

        Assert.DoesNotThrow(() => MarkdownToFlowDocument.Render(soup));
        Assert.DoesNotThrow(() => MarkdownToFlowDocument.Render(soup + "\n\n" + soup));
    }

    // ===================== helpers =====================

    /// <summary>Runs the message pump for a while (a real DispatcherTimer needs a pump to fire).</summary>
    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var stopper = new DispatcherTimer(duration, DispatcherPriority.Background, (_, _) => frame.Continue = false,
            Dispatcher.CurrentDispatcher);
        stopper.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            stopper.Stop();
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NotePadClone.sln")))
            dir = dir.Parent;

        Assert.That(dir, Is.Not.Null, "could not find NotePadClone.sln - the source-level guard needs the source tree");
        return dir!.FullName;
    }
}