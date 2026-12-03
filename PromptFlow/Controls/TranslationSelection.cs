namespace PromptFlow.Controls;

public readonly record struct SelectionSpan(int Start, int Count);

/// <summary>
/// Selection math for the translated preview. Only translated lines participate:
/// the caller passes their lengths in display order and the two endpoints of the
/// drag. Source lines are not part of the model at all, which is what keeps them out
/// of the copied payload even when a selection starts in one line and ends two
/// source lines below.
/// </summary>
public static class TranslationSelection
{
    public static SelectionSpan[] Compute(IReadOnlyList<int> lengths, int anchorBox, int anchorIndex, int focusBox, int focusIndex)
    {
        ArgumentNullException.ThrowIfNull(lengths);
        var spans = new SelectionSpan[lengths.Count];
        if (lengths.Count == 0) return spans;

        anchorBox = Math.Clamp(anchorBox, 0, lengths.Count - 1);
        focusBox = Math.Clamp(focusBox, 0, lengths.Count - 1);
        anchorIndex = Math.Clamp(anchorIndex, 0, Math.Max(0, lengths[anchorBox]));
        focusIndex = Math.Clamp(focusIndex, 0, Math.Max(0, lengths[focusBox]));

        int firstBox, lastBox, firstIndex, lastIndex;
        if (anchorBox < focusBox || (anchorBox == focusBox && anchorIndex <= focusIndex))
        {
            (firstBox, firstIndex, lastBox, lastIndex) = (anchorBox, anchorIndex, focusBox, focusIndex);
        }
        else
        {
            (firstBox, firstIndex, lastBox, lastIndex) = (focusBox, focusIndex, anchorBox, anchorIndex);
        }

        for (var i = 0; i < lengths.Count; i++)
        {
            var length = lengths[i];
            if (i < firstBox || i > lastBox || length == 0) continue;

            int start, count;
            if (firstBox == lastBox)
            {
                start = firstIndex;
                count = lastIndex - firstIndex;
            }
            else if (i == firstBox)
            {
                start = firstIndex;
                count = length - firstIndex;
            }
            else if (i == lastBox)
            {
                start = 0;
                count = lastIndex;
            }
            else
            {
                start = 0;
                count = length;
            }

            start = Math.Clamp(start, 0, length);
            count = Math.Clamp(count, 0, length - start);
            spans[i] = new SelectionSpan(start, count);
        }
        return spans;
    }
}
