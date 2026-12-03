using PromptFlow.Controls;

namespace PromptFlow.Tests;

public class TranslationSelectionTests
{
    [Fact]
    public void Selects_across_boxes_in_display_order()
    {
        var spans = TranslationSelection.Compute([10, 10, 10], anchorBox: 0, anchorIndex: 2, focusBox: 2, focusIndex: 4);

        Assert.Equal(new SelectionSpan(2, 8), spans[0]);
        Assert.Equal(new SelectionSpan(0, 10), spans[1]);
        Assert.Equal(new SelectionSpan(0, 4), spans[2]);
    }

    [Fact]
    public void Dragging_backwards_yields_the_same_range()
    {
        var forward = TranslationSelection.Compute([10, 10, 10], 0, 2, 2, 4);
        var backward = TranslationSelection.Compute([10, 10, 10], 2, 4, 0, 2);

        Assert.Equal(forward, backward);
    }

    [Fact]
    public void Same_box_selection_uses_the_smaller_index_as_start()
    {
        Assert.Equal(new SelectionSpan(2, 4), TranslationSelection.Compute([10], 0, 6, 0, 2)[0]);
        Assert.Equal(new SelectionSpan(2, 4), TranslationSelection.Compute([10], 0, 2, 0, 6)[0]);
    }

    [Fact]
    public void Empty_translated_line_inside_the_range_stays_empty()
    {
        var spans = TranslationSelection.Compute([5, 0, 5], 0, 1, 2, 2);

        Assert.Equal(new SelectionSpan(1, 4), spans[0]);
        Assert.Equal(new SelectionSpan(0, 0), spans[1]);
        Assert.Equal(new SelectionSpan(0, 2), spans[2]);
    }

    [Fact]
    public void Indices_are_clamped_to_the_line_bounds()
    {
        var spans = TranslationSelection.Compute([5], 0, 99, 0, -3);

        Assert.Equal(new SelectionSpan(0, 5), spans[0]);
    }

    [Fact]
    public void No_boxes_means_no_selection()
        => Assert.Empty(TranslationSelection.Compute([], 0, 0, 0, 0));
}
