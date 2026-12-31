using FluentAssertions;
using ValuePulse.Backend.API.Services.Collab;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>
/// Ask across meetings and mail: answers only from recordings shared with the person and their own mailbox; every
/// claim cites a recording moment or an email with words that are really there; claims whose dates, owners or figures
/// are not in the cited words are marked not supported.
/// </summary>
public sealed class CollabCitedAskTests : IDisposable
{
    private const long Company = 8100, Nadia = 8101, Hazel = 8102, Iris = 8103, OtherCompany = 8200, Oz = 8201;
    private readonly CollabCitedAskWorld _w = new();
    private readonly Guid _rec;

    private static readonly CollabSegment[] Transcript =
    {
        new(0, 6, "Good morning, this is the depot review."),
        new(600, 609, "We had 12 complaints from Tidewater Garden Supply about late deliveries, mostly from the Leeds depot."),
        new(609, 615, "Happy to discuss offline."),
        new(1200, 1210, "The vendor quoted 60 weeks for delivery of the loading bays, which is longer than we planned."),
    };

    public CollabCitedAskTests()
    {
        _w.User(Company, Nadia, "Nadia Ferrow", "nadia@ask-test.local");
        _w.User(Company, Hazel, "Hazel Quint", "hazel@ask-test.local");
        _w.User(Company, Iris, "Iris Calloway", "iris@ask-test.local");
        _w.User(OtherCompany, Oz, "Oz Other", "oz@ask-test.local");
        _rec = _w.Recording(Company, Nadia, "Depot review", Transcript, new[] { "hazel@ask-test.local" });
        _w.Mail.Add(Nadia, new CollabAskMail("<tw-1@ask-test.local>", "Greta Holm <greta@tidewater.test>", "nadia@ask-test.local", new DateTime(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc),
            "Late deliveries", "We need a recovery plan from you by 15 January, or we will move some volume to another carrier."));
        _w.Mail.Add(Hazel, new CollabAskMail("<hz-1@ask-test.local>", "Ravi Mendis <ravi@ask-test.local>", "hazel@ask-test.local", new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc),
            "Tidewater renewal", "Confidential: we can offer Tidewater 6.5% off at renewal."));
    }

    public void Dispose() => _w.Dispose();

    /// <summary>Returns the given answer for the question, "yes" to support checks unless told otherwise; records prompts.</summary>
    private sealed class Model(string answer, Func<string, bool>? stated = null) : ICollabAskModel
    {
        public readonly List<string> Prompts = new();
        public Task<string> CompleteAsync(long companyId, long userId, string prompt, int maxTokens, CancellationToken ct)
        {
            lock (Prompts) Prompts.Add(prompt);
            if (prompt.TrimEnd().EndsWith("yes or no.")) return Task.FromResult(stated == null || stated(prompt) ? "yes" : "no");
            // "@600" in the scripted answer = the id the prompt gave the recording part starting at 10:00
            var ids = System.Text.RegularExpressions.Regex.Matches(prompt, @"\[(R\d+)\] Meeting recording ""[^""]*"", (\d+):(\d\d)")
                .ToDictionary(m => (int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value)).ToString(), m => m.Groups[1].Value);
            return Task.FromResult(System.Text.RegularExpressions.Regex.Replace(answer, @"@(\d+)", m => ids.GetValueOrDefault(m.Groups[1].Value, "R-missing")));
        }
    }

    private static string Answer(params (string Text, (string Id, string Quote)[] Cites)[] claims) =>
        System.Text.Json.JsonSerializer.Serialize(new { claims = claims.Select(c => new { text = c.Text, cites = c.Cites.Select(x => new { id = x.Id, quote = x.Quote }) }), answerable = true });

    [Fact]
    public async Task A_two_source_answer_cites_the_recording_moment_and_the_email()
    {
        var model = new Model(Answer(
            ("The meeting noted 12 complaints from Tidewater Garden Supply, mostly from the Leeds depot.", new[] { ("@600", "We had 12 complaints from Tidewater Garden Supply about late deliveries, mostly from the Leeds depot") }),
            ("Tidewater asked for a recovery plan by 15 January.", new[] { ("E1", "We need a recovery plan from you by 15 January") })));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "How many Tidewater complaints did we discuss, and by when does Tidewater want a recovery plan?" }, default);

        a.Answered.Should().BeTrue();
        a.Claims.Should().OnlyContain(c => c.Status == "supported");
        var rec = a.Claims[0].Citations.Single();
        rec.Kind.Should().Be("recording");
        rec.RecordingId.Should().Be(_rec);
        rec.Start.Should().Be(600); rec.End.Should().Be(609);
        var mail = a.Claims[1].Citations.Single();
        mail.Kind.Should().Be("email");
        mail.MessageId.Should().Be("<tw-1@ask-test.local>");
        mail.Quote.Should().Be("We need a recovery plan from you by 15 January");
    }

    [Fact]
    public async Task An_invented_date_owner_or_figure_is_marked_not_supported()
    {
        var model = new Model(Answer(
            ("The vendor quoted 40 weeks for the loading bays.", new[] { ("@1200", "The vendor quoted 60 weeks for delivery of the loading bays") }),
            ("Hazel will send the recovery plan by 15 January.", new[] { ("E1", "We need a recovery plan from you by 15 January") }),
            ("Tidewater wants the plan by Friday.", new[] { ("E1", "We need a recovery plan from you by 15 January") })));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What did the vendor quote for loading bays and Tidewater want?" }, default);

        a.Claims.Should().OnlyContain(c => c.Status == "unsupported" && c.Citations.Count == 0);
        a.Claims[0].Reason.Should().Contain("40");
        a.Claims[1].Reason.Should().Contain("hazel");
        a.Claims[2].Reason.Should().Contain("friday");
        a.Answered.Should().BeFalse();
        a.Text.Should().Contain(CollabCitedAskService.Unsupported + " The vendor quoted 40 weeks");
    }

    [Fact]
    public async Task Quotes_not_in_the_source_unknown_sources_and_uncited_claims_are_not_supported()
    {
        var model = new Model(Answer(
            ("Tidewater will cancel all orders.", new[] { ("E1", "we will cancel all orders immediately and for good") }),
            ("The board approved the budget.", new[] { ("E9", "the board approved the budget for next year") }),
            ("Tidewater is a long-standing customer.", Array.Empty<(string, string)>())));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What will Tidewater do?" }, default);
        a.Claims.Select(c => c.Status).Should().Equal("unsupported", "unsupported", "unsupported");
        a.Claims[1].Reason.Should().Contain("not one of the sources");
    }

    [Fact]
    public async Task A_claim_the_cited_words_do_not_state_is_not_supported()
    {
        var model = new Model(Answer(("Tidewater complained 12 times, mostly about the Leeds depot, and was happy with the service.",
            new[] { ("@600", "We had 12 complaints from Tidewater Garden Supply about late deliveries, mostly from the Leeds depot") })), stated: p => !(p.Contains("happy") && p.Contains("Source text")));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "Tidewater complaints?" }, default);
        a.Claims.Single().Status.Should().Be("unsupported");
        a.Claims.Single().Reason.Should().Contain("don't state");
    }

    [Fact]
    public async Task A_true_claim_that_does_not_answer_the_question_is_shown_as_related_not_as_an_answer()
    {
        var model = new Model(Answer(("The vendor quoted 60 weeks for the loading bays.", new[] { ("@1200", "The vendor quoted 60 weeks for delivery of the loading bays") })),
            stated: p => !p.StartsWith("Question:"));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What did the vendor quote for the loading bays?" }, default);
        a.Claims.Single().Status.Should().Be("supported");
        a.Claims.Single().Answers.Should().BeFalse();
        a.Answered.Should().BeFalse();
        a.Text.Should().Be("Your meetings and mail don't answer this.\nRelated, from your sources:\nThe vendor quoted 60 weeks for the loading bays. [1]");
    }

    [Fact]
    public async Task Words_cited_under_the_wrong_source_are_cited_where_they_are()
    {
        var model = new Model(Answer(("Tidewater wants a recovery plan by 15 January.", new[] { ("@600", "We need a recovery plan from you by 15 January") })));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "By when does Tidewater want a recovery plan, and how many complaints?" }, default);
        var c = a.Claims.Single();
        c.Status.Should().Be("supported");
        c.Citations.Single().Kind.Should().Be("email");
        c.Citations.Single().MessageId.Should().Be("<tw-1@ask-test.local>");
    }

    [Fact]
    public async Task A_small_wording_difference_is_corrected_to_the_source_words()
    {
        var model = new Model(Answer(("The vendor quoted 60 weeks for the loading bays.", new[] { ("@1200", "the vendor quoted sixty weeks for delivery of the loading bays which is longer than planned") })));
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What did the vendor quote for the loading bays?" }, default);
        var c = a.Claims.Single();
        c.Status.Should().Be("supported");
        c.Citations.Single().Quote.Should().Be("The vendor quoted 60 weeks for delivery of the loading bays, which is longer than we planned");
        c.Citations.Single().Start.Should().Be(1200);
    }

    [Fact]
    public async Task Someone_the_recording_is_not_shared_with_gets_nothing_from_it()
    {
        var model = new Model(Answer(("The meeting noted 12 complaints from Tidewater Garden Supply.", new[] { ("@600", "We had 12 complaints from Tidewater Garden Supply about late deliveries") })));
        var a = await _w.Service(model).AskAsync(Company, Iris, new CollabCitedAskInput { Question = "How many Tidewater complaints did we discuss?" }, default);
        a.RecordingsUsed.Should().Be(0);
        a.Claims.Should().BeEmpty("nothing was sent to the model: Iris can see no recording and has no matching mail");
        model.Prompts.Should().BeEmpty();

        var named = () => _w.Service(model).AskAsync(Company, Iris, new CollabCitedAskInput { Question = "Tidewater complaints?", RecordingIds = new() { _rec } }, default);
        (await named.Should().ThrowAsync<CollabException>()).Which.Status.Should().Be(403);
        var other = () => _w.Service(model).AskAsync(OtherCompany, Oz, new CollabCitedAskInput { Question = "Tidewater complaints?", RecordingIds = new() { _rec } }, default);
        (await other.Should().ThrowAsync<CollabException>()).Which.Status.Should().Be(404);
        model.Prompts.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_askers_own_mailbox_is_read_and_a_meeting_guest_sees_the_recording()
    {
        var model = new Model(Answer());
        await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What renewal discount can we offer Tidewater?" }, default);
        _w.Mail.Opened.Should().Equal(Nadia);
        model.Prompts.Should().ContainSingle();
        model.Prompts[0].Should().NotContain("6.5").And.NotContain("hz-1");

        var guest = new Model(Answer());
        await _w.Service(guest).AskAsync(Company, Hazel, new CollabCitedAskInput { Question = "How many Tidewater complaints did we discuss?" }, default);
        guest.Prompts[0].Should().Contain("12 complaints from Tidewater");
    }

    [Fact]
    public async Task Nothing_supported_says_the_sources_do_not_answer_and_keeps_gaps_marked()
    {
        var model = new Model("{\"claims\": [{\"text\": \"The sources don't say what penalty the contract sets.\", \"cites\": []}], \"answerable\": false}");
        var a = await _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "What late delivery penalty is in the Tidewater contract?" }, default);
        a.Answered.Should().BeFalse();
        a.Claims.Single().Status.Should().Be("gap");
        a.Text.Should().StartWith("Your meetings and mail don't answer this.");
    }

    [Fact]
    public void A_question_is_judged_whole_and_part_by_part()
    {
        CollabCitedAskService.Parts("Why did the lift fail inspection and by when must it be fixed, and when can they replace the sensor and at what cost?")
            .Should().Equal("Why did the lift fail inspection and by when must it be fixed, and when can they replace the sensor and at what cost?",
                "Why did the lift fail inspection", "by when must it be fixed", "when can they replace the sensor", "at what cost");
    }

    [Fact]
    public void Material_facts_are_numbers_dates_and_names()
    {
        CollabCitedAskService.Material("Hazel will send it by Tuesday 12 January, costing $2,400 (forty units).")
            .Should().Equal("hazel", "tuesday", "12", "january", "2400", "40");
        CollabCitedAskService.Material("The team may revisit it.").Should().BeEmpty();
    }

    private static CollabAskPassage Said(string text) => new()
    {
        Id = "R1", Kind = "recording", RecordingId = Guid.NewGuid(), RecordingTitle = "Supplier review", Segments = new() { new CollabSegment(100, 110, text) }, Text = text,
    };

    /// <summary>The figure check reads a spelled-out number as one number and a scale word as part of it, so a wrong figure
    /// fails even when the model's own check says yes.</summary>
    [Theory]
    [InlineData("We logged twenty five complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 5 complaints last month.")]
    [InlineData("We logged twenty-five complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 20 complaints last month.")]
    [InlineData("We logged three hundred complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 3 complaints last month.")]
    [InlineData("We logged forty five complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 40 complaints last month.")]
    [InlineData("Revenue from the Harbour line reached 2.4 million last year.", "Revenue from the Harbour line reached 2.4 billion last year.")]
    [InlineData("Revenue from the Harbour line reached 2.4 million last year.", "Revenue from the Harbour line reached 2.4 last year.")]
    [InlineData("Revenue from the Harbour line reached two thousand five hundred last year.", "Revenue from the Harbour line reached 2000 last year.")]
    [InlineData("Revenue from the Harbour line reached 2.4m last year.", "Revenue from the Harbour line reached 2.4 thousand last year.")]
    public async Task A_wrong_figure_is_not_supported_however_the_number_is_written(string source, string claim)
    {
        var svc = new CollabCitedAskService(null!, _w.Mail, new Model(""), Microsoft.Extensions.Logging.Abstractions.NullLogger<CollabCitedAskService>.Instance);
        var claims = await svc.VerifyAsync(Company, Nadia, new[] { new CollabAskDraftClaim(claim, new[] { new CollabAskDraftCite("R1", source) }) }, new[] { Said(source) }, default);
        claims[0].Status.Should().Be("unsupported");
        claims[0].Citations.Should().BeEmpty();
        claims[0].Reason.Should().StartWith("not in the cited words");
    }

    [Theory]
    [InlineData("We logged twenty five complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 25 complaints last month.")]
    [InlineData("We logged three hundred and five complaints from Saltmarsh Riders last month.", "Saltmarsh Riders logged 305 complaints last month.")]
    [InlineData("Revenue from the Harbour line reached 2.4 million last year.", "Revenue from the Harbour line reached 2,400,000 last year.")]
    [InlineData("Revenue from the Harbour line reached $2.4M last year.", "Revenue from the Harbour line reached 2.4 million last year.")]
    [InlineData("Revenue from the Harbour line reached two thousand five hundred last year.", "Revenue from the Harbour line reached 2,500 last year.")]
    public async Task The_same_figure_written_another_way_is_supported(string source, string claim)
    {
        var svc = new CollabCitedAskService(null!, _w.Mail, new Model(""), Microsoft.Extensions.Logging.Abstractions.NullLogger<CollabCitedAskService>.Instance);
        var claims = await svc.VerifyAsync(Company, Nadia, new[] { new CollabAskDraftClaim(claim, new[] { new CollabAskDraftCite("R1", source) }) }, new[] { Said(source) }, default);
        claims[0].Status.Should().Be("supported", claims[0].Reason);
        claims[0].Citations.Should().ContainSingle();
    }

    [Fact]
    public void Separate_numbers_stay_separate()
    {
        CollabCitedAskService.Tokens("five, six and seven boxes; twenty twenty").Select(t => t.Norm)
            .Should().Equal("5", "6", "and", "7", "boxes", "20", "20");
        CollabCitedAskService.Material("We moved twenty five crates and 2.4 million euros.").Should().Equal("25", "2400000");
    }

    [Fact]
    public async Task More_than_five_named_recordings_are_refused_before_anything_is_read()
    {
        var ids = Enumerable.Range(0, 5).Select(i => _w.Recording(Company, Nadia, $"Depot {i}", Transcript, Array.Empty<string>())).Append(_rec).ToList();
        var model = new Model(Answer());
        var ask = () => _w.Service(model).AskAsync(Company, Nadia, new CollabCitedAskInput { Question = "Tidewater complaints?", RecordingIds = ids }, default);
        (await ask.Should().ThrowAsync<CollabException>()).Which.Status.Should().Be(400);
        model.Prompts.Should().BeEmpty();
        _w.Mail.Opened.Should().BeEmpty();
    }
}
