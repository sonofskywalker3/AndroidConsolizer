using System.Collections.Generic;
using AndroidConsolizer.ButtonMapping;
using Xunit;
using static AndroidConsolizer.ButtonMapping.PadButton;

namespace AndroidConsolizer.Tests
{
    public class ButtonMapTests
    {
        private static ButtonMapRow Row(string from, string to)
        {
            Assert.True(ButtonMapParser.TryParse(from, to, out ButtonMapRow row, out string error), error);
            return row;
        }

        private static ButtonMapResolver Map(params (string From, string To)[] rows)
        {
            var parsed = new List<ButtonMapRow>();
            foreach ((string from, string to) in rows) parsed.Add(Row(from, to));
            return new ButtonMapResolver(parsed);
        }

        // ---------- parser ----------

        [Theory]
        [InlineData("LeftShoulder", "None", None, LeftShoulder, None, null)]
        [InlineData("LeftStick+A", "Key:M", LeftStick, A, None, "M")]
        [InlineData("A", "X", None, A, X, null)]
        [InlineData(" leftstick + a ", "key: M", LeftStick, A, None, "M")]
        [InlineData("dpadup", "none", None, DPadUp, None, null)]
        public void Parser_reads_a_row(string from, string to, PadButton first, PadButton button, PadButton toButton, string toKey)
        {
            Assert.Equal(new ButtonMapRow(first, button, toButton, toKey), Row(from, to));
        }

        [Theory]
        [InlineData("A+A", "X")]
        [InlineData("Banana", "X")]
        [InlineData("A", "Banana")]
        [InlineData("A+B+X", "Y")]
        [InlineData("None", "A")]
        [InlineData("None+A", "X")]
        [InlineData("A", "Key:")]
        [InlineData("3", "X")]
        [InlineData("A,B", "X")]
        [InlineData("", "X")]
        [InlineData("A", null)]
        public void Parser_refuses_a_bad_row_and_says_why(string from, string to)
        {
            Assert.False(ButtonMapParser.TryParse(from, to, out ButtonMapRow row, out string error));
            Assert.Null(row);
            Assert.False(string.IsNullOrEmpty(error));
        }

        [Theory]
        [InlineData("LeftShoulder", "None")]
        [InlineData("LeftStick+A", "Key:M")]
        [InlineData("A", "X")]
        public void Parser_writes_back_what_it_read(string from, string to)
        {
            ButtonMapRow row = Row(from, to);
            Assert.Equal(from, ButtonMapParser.FormatFrom(row));
            Assert.Equal(to, ButtonMapParser.FormatTo(row));
        }

        [Fact]
        public void A_later_row_replaces_an_earlier_one_with_the_same_from()
        {
            List<ButtonMapRow> kept = ButtonMapParser.Normalize(new[] { Row("A", "X"), Row("B", "Y"), Row("A", "None") });
            Assert.Equal(new[] { Row("B", "Y"), Row("A", "None") }, kept);
        }

        // ---------- resolver ----------

        /// <summary>Feeds one tick per input and returns the last tick's buttons.</summary>
        private static PadButton Run(ButtonMapResolver map, List<string> keys, params PadButton[] ticks)
        {
            PadButton last = None;
            foreach (PadButton tick in ticks) last = map.Resolve(tick, keys);
            return last;
        }

        [Fact]
        public void An_empty_map_changes_nothing()
        {
            var map = Map();
            Assert.True(map.IsEmpty);
            Assert.Equal(A | LeftTrigger | DPadLeft, Run(map, new List<string>(), A | LeftTrigger | DPadLeft));
        }

        [Fact]
        public void A_button_mapped_to_nothing_does_nothing()
        {
            Assert.Equal(A, Run(Map(("LeftShoulder", "None")), null, LeftShoulder | A));
        }

        [Fact]
        public void A_button_acts_as_its_target_and_targets_do_not_chain()
        {
            var map = Map(("A", "B"), ("B", "X"));
            Assert.Equal(B, Run(map, null, A));
        }

        [Fact]
        public void A_button_mapped_to_a_key_holds_the_key_only()
        {
            var keys = new List<string>();
            Assert.Equal(None, Run(Map(("A", "Key:M")), keys, A));
            Assert.Equal(new[] { "M" }, keys);
            Run(Map(("A", "Key:M")), keys, None);
            Assert.Empty(keys);
        }

        [Fact]
        public void A_combination_needs_the_first_button_held_first()
        {
            Assert.Equal(LeftStick | Y, Run(Map(("LeftStick+A", "Y")), null, LeftStick, LeftStick | A));
            Assert.Equal(LeftStick | Y, Run(Map(("LeftStick+A", "Y")), null, LeftStick | A));
            Assert.Equal(A | LeftStick, Run(Map(("LeftStick+A", "Y")), null, A, A | LeftStick));
        }

        [Fact]
        public void A_combination_lasts_until_its_second_button_is_released()
        {
            var map = Map(("LeftStick+A", "Y"));
            Assert.Equal(Y, Run(map, null, LeftStick, LeftStick | A, A));
            Assert.Equal(None, map.Resolve(None, null));
            Assert.Equal(A, map.Resolve(A, null));
        }

        [Fact]
        public void The_second_button_follows_its_own_row_outside_the_combination()
        {
            var map = Map(("LeftStick+A", "Y"), ("A", "B"));
            Assert.Equal(B, Run(map, null, A));
            Assert.Equal(LeftStick | Y, Run(map, null, None, LeftStick, LeftStick | A));
        }

        [Fact]
        public void A_first_button_mapped_to_nothing_works_as_a_modifier_only()
        {
            var map = Map(("LeftStick", "None"), ("LeftStick+A", "Y"));
            Assert.Equal(None, Run(map, null, LeftStick));
            Assert.Equal(Y, map.Resolve(LeftStick | A, null));
        }

        [Fact]
        public void The_earlier_row_wins_when_two_combinations_share_a_second_button()
        {
            var map = Map(("LeftStick+A", "Y"), ("RightStick+A", "X"));
            Assert.Equal(LeftStick | RightStick | Y, Run(map, null, LeftStick | RightStick, LeftStick | RightStick | A));
        }

        [Fact]
        public void Reset_forgets_a_held_combination()
        {
            var map = Map(("LeftStick+A", "Y"));
            Run(map, null, LeftStick, LeftStick | A);
            map.Reset();
            // A is seen as newly pressed with the first button held: the combination starts again.
            Assert.Equal(LeftStick | Y, map.Resolve(LeftStick | A, null));
            map.Reset();
            Assert.Equal(A, Run(map, null, A, A));
        }

        // ---------- the way out ----------

        [Fact]
        public void Start_and_Back_held_five_seconds_fires_once()
        {
            var hold = new EscapeHold();
            for (int i = 1; i < EscapeHold.HoldTicks; i++)
                Assert.False(hold.Update(Start | Back | A));
            Assert.True(hold.Update(Start | Back));
            for (int i = 0; i < EscapeHold.HoldTicks * 2; i++)
                Assert.False(hold.Update(Start | Back));

            hold.Update(None);
            bool fired = false;
            for (int i = 0; i < EscapeHold.HoldTicks; i++) fired = hold.Update(Start | Back);
            Assert.True(fired);
        }

        [Fact]
        public void One_of_the_two_alone_never_fires_and_a_gap_starts_the_count_again()
        {
            var hold = new EscapeHold();
            for (int i = 0; i < EscapeHold.HoldTicks * 2; i++)
                Assert.False(hold.Update(Start));
            for (int i = 1; i < EscapeHold.HoldTicks; i++) hold.Update(Start | Back);
            Assert.False(hold.Update(Back));
            Assert.False(hold.Update(Start | Back));
        }
    }
}
