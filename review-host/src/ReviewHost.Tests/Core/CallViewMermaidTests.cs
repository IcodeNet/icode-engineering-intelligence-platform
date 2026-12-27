using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class CallViewMermaidTests
{
    private static CallViewDiagram Diagram(string fromLabel, string toLabel, string callee) =>
        new(new[] { new CallViewParticipant("a", fromLabel), new CallViewParticipant("b", toLabel) }, new[] { new CallViewMessage(0, 1, callee) });

    /// <summary>A diagram of <see cref="CallViewMermaid.MinSteps"/> steps, the fewest that is shown: a call, a call within the callee and a call back.</summary>
    private static CallViewDiagram ThreeSteps(string fromLabel, string toLabel, string callee) =>
        new(new[] { new CallViewParticipant("a", fromLabel), new CallViewParticipant("b", toLabel) },
            new[] { new CallViewMessage(0, 1, callee), new CallViewMessage(1, 1, callee), new CallViewMessage(1, 0, callee) });

    [Fact]
    public void Render_WritesAFencedSequenceDiagramWithAliases()
    {
        var lines = CallViewMermaid.Render(Diagram("CheckoutService", "StockClient", "Reserve"));

        Assert.Equal(new[]
        {
            "```mermaid",
            "sequenceDiagram",
            "    participant p1_CheckoutService as CheckoutService",
            "    participant p2_StockClient as StockClient",
            "    p1_CheckoutService->>p2_StockClient: Reserve()",
            "```",
        }, lines);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("participant")]
    [InlineData("note")]
    [InlineData("")]
    public void ParticipantIds_AreUniqueAndNeverAKeyword(string label)
    {
        var id = CallViewMermaid.ParticipantId(0, CallViewMermaid.CleanLabel(label));
        Assert.Matches("^p1(_[A-Za-z0-9_]+)?$", id);
        Assert.NotEqual(label, id);
    }

    [Fact]
    public void HostileNames_CannotEscapeTheDiagramOrTheFence()
    {
        var hostile = new[]
        {
            "x\n```\n<script>alert(1)</script>",
            "%%{init: {'theme':'dark'}}%%",
            "a; click p1 call evil()",
            "b --> c ->> d",
            "e #35; f %% comment",
            "</details><img src=x onerror=alert(1)>",
            "`code` ~~~ fence",
            "link p1: Docs @ https://example.invalid",
            "‮evil​",
            "[x](javascript:alert(1))",
        };
        foreach (var name in hostile)
        {
            var section = new List<string>();
            CallViewMermaid.AppendSection(section, ThreeSteps(name, name + "2", name));
            var text = string.Join("\n", section);

            // Exactly one fence opens and one closes, and only the section's own HTML is present.
            Assert.Equal(2, section.Count(l => l.StartsWith("```", StringComparison.Ordinal)));
            Assert.Equal(1, CountOf(text, "<details>"));
            Assert.Equal(1, CountOf(text, "</details>"));
            var body = section.SkipWhile(l => l != "sequenceDiagram").Skip(1).TakeWhile(l => l != "```").ToList();
            Assert.Equal(5, body.Count);
            foreach (var line in body)
            {
                Assert.DoesNotContain("`", line);
                Assert.DoesNotContain("~", line);
                Assert.DoesNotContain("%", line);
                Assert.DoesNotContain("#", line);
                Assert.DoesNotContain(";", line);
                Assert.DoesNotContain("<", line);
                Assert.DoesNotContain("{", line);
                Assert.DoesNotContain("[", line);
                Assert.DoesNotContain("-->", line);
                Assert.DoesNotMatch(@"(?i)\b(click|link|links|init|call|href)\b", line.Replace("->>", " "));
                Assert.Matches(@"^    (participant p\d_[A-Za-z0-9_]* as [A-Za-z0-9 _./()-]+|p\d_[A-Za-z0-9_]*->>p\d_[A-Za-z0-9_]*: [A-Za-z0-9 _./()-]+)$", line);
                // Only the message arrow itself: no other arrow forms inside a label.
                Assert.True(CountOf(line, "->>") <= 1);
            }
        }
    }

    [Theory]
    [InlineData("click", "click_")]
    [InlineData("onClick", "onClick")]
    [InlineData("a--b", "a-b")]
    [InlineData("名前", "__")]
    [InlineData("order-service.ts", "order-service.ts")]
    public void CleanLabel_KeepsSafeTextAndNeutralisesTheRest(string input, string expected)
    {
        Assert.Equal(expected, CallViewMermaid.CleanLabel(input));
    }

    [Fact]
    public void CleanLabel_IsCutToTheMaximumLength()
    {
        var label = CallViewMermaid.CleanLabel(new string('a', 500));
        Assert.Equal(CallViewMermaid.MaxLabelLength, label.Length);
        Assert.EndsWith("...", label);
    }

    [Fact]
    public void AppendSection_WritesNothingWithoutADiagram()
    {
        var lines = new List<string>();
        CallViewMermaid.AppendSection(lines, null);
        CallViewMermaid.AppendSection(lines, new CallViewDiagram(Array.Empty<CallViewParticipant>(), Array.Empty<CallViewMessage>()));
        Assert.Empty(lines);
    }

    [Fact]
    public void AppendSection_LeavesOutAViewOfFewerThanThreeSteps()
    {
        var lines = new List<string>();
        CallViewMermaid.AppendSection(lines, Diagram("Orders", "Ledger", "Post"));
        var two = new CallViewDiagram(ThreeSteps("Orders", "Ledger", "Post").Participants, ThreeSteps("Orders", "Ledger", "Post").Messages.Take(2).ToList());
        CallViewMermaid.AppendSection(lines, two);
        Assert.Empty(lines);

        CallViewMermaid.AppendSection(lines, ThreeSteps("Orders", "Ledger", "Post"));
        Assert.Equal(3, lines.Count(l => l.Contains("->>", StringComparison.Ordinal)));
    }

    [Fact]
    public void StepCount_CountsOnlyTheArrowsThatAreDrawn()
    {
        var diagram = new CallViewDiagram(ThreeSteps("Orders", "Ledger", "Post").Participants,
            new[] { new CallViewMessage(0, 1, "Post"), new CallViewMessage(1, 0, "Ack"), new CallViewMessage(0, 5, "Lost"), new CallViewMessage(-1, 0, "Lost") });

        Assert.Equal(2, CallViewMermaid.StepCount(diagram));
        Assert.Equal(2, CallViewMermaid.Render(diagram).Count(l => l.Contains("->>", StringComparison.Ordinal)));
        var lines = new List<string>();
        CallViewMermaid.AppendSection(lines, diagram);
        Assert.Empty(lines);
    }

    [Fact]
    public void ReportMd_CarriesTheCollapsedSectionWithItsLabel()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-callview-report-{Guid.NewGuid():N}");
        try
        {
            ArtifactWriter.Write(dir, Array.Empty<ReviewHost.Contracts.Finding>(), callView: ThreeSteps("Orders", "Ledger", "Post"));
            var report = File.ReadAllText(Path.Combine(dir, "report.md"));
            Assert.Contains("<summary><strong>Call view of changed code (drawn from the parsed source, not AI)</strong></summary>", report);
            Assert.Contains("```mermaid", report);
            Assert.Contains("p1_Orders->>p2_Ledger: Post()", report);

            ArtifactWriter.Write(dir, Array.Empty<ReviewHost.Contracts.Finding>());
            Assert.DoesNotContain("mermaid", File.ReadAllText(Path.Combine(dir, "report.md")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Policy_SequenceDiagramIsOnByDefault_AndOffWhenSetFalse()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-callview-policy-{Guid.NewGuid():N}.yml");
        try
        {
            Assert.True(PolicyLoader.LoadReportSequenceDiagram(path).Enabled);
            File.WriteAllText(path, "report:\n  annotations:\n    minSeverity: Major\n");
            Assert.True(PolicyLoader.LoadReportSequenceDiagram(path).Enabled);
            File.WriteAllText(path, "report:\n  sequenceDiagram:\n    enabled: false\n");
            Assert.False(PolicyLoader.LoadReportSequenceDiagram(path).Enabled);
            File.WriteAllText(path, "report:\n  sequenceDiagram:\n    enabled: true\n");
            Assert.True(PolicyLoader.LoadReportSequenceDiagram(path).Enabled);
            Assert.DoesNotContain(PolicyValidator.Validate(path), w => w.Contains("sequenceDiagram", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
