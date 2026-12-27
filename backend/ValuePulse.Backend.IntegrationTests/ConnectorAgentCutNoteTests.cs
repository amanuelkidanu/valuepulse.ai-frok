using FluentAssertions;
using ValuePulse.Backend.API.Services.Connectors;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests
{
    /// <summary>S12272 (A7): when the connector agent clips a long tool result for the model, the "(cut: ...)" note must survive.</summary>
    public class ConnectorAgentCutNoteTests
    {
        private const string Note = "(cut: result longer than 256 KB)";

        [Fact]
        public void Clip_keeps_the_cut_note_at_the_end()
        {
            var text = string.Join("\n", Enumerable.Range(1, 20000).Select(i => $"line {i:D7}")) + "\n" + Note;
            var r = ConnectorAgent.ClipKeepingCutNote(text, 7000);
            r.Length.Should().BeLessThanOrEqualTo(7000 + 2);
            r.Should().StartWith("line 0000001");
            r.Should().EndWith(Note);
        }

        [Fact]
        public void Clip_without_a_note_is_the_plain_clip()
        {
            var text = new string('a', 9000);
            ConnectorAgent.ClipKeepingCutNote(text, 7000).Should().Be(new string('a', 7000) + "…");
            ConnectorAgent.ClipKeepingCutNote("short", 7000).Should().Be("short");
        }
    }
}
