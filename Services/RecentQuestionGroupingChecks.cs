using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class RecentQuestionGroupingChecks
{
    internal static void Run(string file)
    {
        var lines = new List<string>();
        void Check(string name, bool ok)
        {
            lines.Add((ok ? "PASS " : "FAIL ") + name); File.WriteAllLines(file, lines);
            if (!ok) throw new InvalidOperationException(name);
        }
        WorkflowStep Step(string question = "Which shops do you visit?", int mark = 1) => new()
        {
            Kind = "click", Url = "https://example.test/survey", Selector = "#option" + mark,
            Hints = new() { Question = question, QuestionSource = "accessible", Text = "Choice " + mark, Group = new() { Role = "fieldset", Name = question } },
            Fingerprint = new() { TargetKind = "button", Marks = Enumerable.Range(mark * 10, 4).Select(i => "h:" + i.ToString("x8")).ToList() },
            Page = new() { Doc = "document1" }
        };
        bool Evidence(params WorkflowStep[] steps) => StepPageGrouping.Detect(steps).Reasons[^1].Contains("recent question context kept");
        void Rejected(string name, Action<WorkflowStep, WorkflowStep> change)
        {
            var a = Step(); var b = Step(mark: 2); change(a, b); Check(name, !Evidence(a, b));
        }
        var first = Step(); var second = Step(mark: 2);
        Check("different answers retain one question despite replaced outline", Evidence(first, second) && StepPageGrouping.Detect([first, second]).PageOf[^1] == 0);
        Rejected("different question preserves boundary", (a,b) => b.Hints!.Question = "Which shops do you avoid?");
        Rejected("same caption without question is insufficient", (a,b) => { a.Hints = new() { Text = "Next" }; b.Hints = new() { Text = "Next" }; });
        Rejected("confirmed document change cannot be overridden", (a,b) => b.Page!.Doc = "document2");
        Rejected("different website", (a,b) => b.Url = "https://another.test/survey");
        Rejected("different URL path", (a,b) => b.Url += "/next");
        Rejected("different SPA fragment", (a,b) => b.Url += "#next");
        Rejected("different tab", (a,b) => b.Context.Page = "popup");
        Rejected("different frame", (a,b) => b.Context.Frames = ["#other"]);
        Rejected("form submission", (a,b) => a.Fingerprint!.Submit = true);
        Rejected("link navigation", (a,b) => a.Fingerprint!.TargetKind = "link");
        Rejected("recorded navigation", (a,b) => a.Kind = "navigate");
        Rejected("Enter submission", (a,b) => { a.Kind = "key"; a.Value = "Enter"; });
        Rejected("different enclosing region", (a,b) => b.Hints!.Regions = [new() { Role = "dialog", Name = "Other question" }]);
        Rejected("different question source", (a,b) => b.Hints!.QuestionSource = "control-name");
        Rejected("truncated question", (a,b) => { a.Hints!.Question = new string('x',1000); b.Hints!.Question = a.Hints.Question; });
        Rejected("sensitive input", (a,b) => b.Sensitive = true);
        Rejected("stored page IDs remain authoritative", (a,b) => { a.Page!.Id = Guid.NewGuid().ToString(); b.Page!.Id = Guid.NewGuid().ToString(); });
        var middle = Step("Other question", 1); middle.Kind = "fill";
        Check("second previous action can supply context", Evidence(Step(), middle, Step(mark: 2)));
        Check("third previous action is out of scope", !Evidence(Step(), middle, Step("Third question", 1), Step(mark: 2)));
        var scroll = Step(); scroll.Kind = "scroll";
        Check("scroll is skipped as question evidence", Evidence(Step(), scroll, Step(mark: 2)));
        Check("scroll alone supplies no question evidence", !Evidence(scroll, Step(mark: 2)));
        Check("long scroll history has bounded lookup", !Evidence(new[] { Step() }.Concat(Enumerable.Range(0, 8).Select(_ => scroll)).Append(Step(mark: 2)).ToArray()));
        var enter = Step(); enter.Kind = "key"; enter.Value = "Enter";
        Check("scroll cannot hide submission barrier", !Evidence(Step(), enter, scroll, Step(mark: 2)));
        var changedScroll = Step(); changedScroll.Kind = "scroll"; changedScroll.Page!.Doc = "document2";
        var unknownDocument = Step(mark: 2); unknownDocument.Page!.Doc = "";
        Check("scroll document change blocks unknown-document fallback", !Evidence(Step(), changedScroll, unknownDocument));
        var masked = Step("Which shops do you avoid?", 2); masked.Question = new() { Pattern = "Which shops do you $IGNORE$?" };
        Check("editable question patterns do not supply recording evidence", !Evidence(Step(), masked));
        var recording = new List<WorkflowStep> { Step(), Step(mark: 2) };
        var ids = recording.Select(s => s.Id).ToArray();
        StepPageGrouping.Track(recording, recording);
        Check("recording tracker assigns same page", recording[0].Page!.Id == recording[1].Page!.Id && recording[1].Page!.Reason.Contains("recent question"));
        var restored = JsonSerializer.Deserialize<List<WorkflowStep>>(JsonSerializer.Serialize(recording))!;
        Check("saved grouping remains stable", StepPageGrouping.Detect(restored).PageOf.Distinct().Count() == 1);
        Check("step order and selectors remain unchanged", ids.SequenceEqual(recording.Select(s => s.Id)) && recording[1].Selector == "#option2");
        var smallBefore = Step("First page"); smallBefore.Fingerprint!.Marks = ["r:00000001", "r:00000002", "h:00000003", "b:00000004"]; smallBefore.Fingerprint.Self = ["b:00000004"];
        var smallAfter = Step("Second page"); smallAfter.Kind = "fill"; smallAfter.Fingerprint!.TargetKind = "text";
        smallAfter.Fingerprint.Marks = ["r:00000001", "r:00000002", "h:00000005", "b:00000006"]; smallAfter.Fingerprint.Self = ["f:00000007"];
        Check("single-heading wizard replacement survives unchanged form landmarks", StepPageGrouping.Detect([smallBefore, smallAfter]).PageOf[^1] == 1);
        smallBefore.Kind = "fill"; smallBefore.Fingerprint.TargetKind = "text";
        Check("heading change caused by typing stays on the same page", StepPageGrouping.Detect([smallBefore, smallAfter]).PageOf[^1] == 0);
        lines.Add("ALL PASSED"); File.WriteAllLines(file, lines);
    }
}
