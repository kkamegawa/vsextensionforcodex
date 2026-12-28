using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private bool reconcilingHistoryRows;

    private int ReconcileHistoryRows(IEnumerable<ThreadSummary> summaries, bool trackLinkedRelationships = true)
    {
        ArgumentNullException.ThrowIfNull(summaries);

        lock (threadHistoryStateGate)
        {
            int filteredCount = 0;
            var desired = new List<ThreadSummary>();
            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (ThreadSummary thread in summaries)
            {
                if (!IsInHistoryScope(thread))
                {
                    continue;
                }

                filteredCount++;
                if (trackLinkedRelationships)
                {
                    TrackLinkedForkRelationship(thread);
                }

                if (string.IsNullOrWhiteSpace(thread.LinkedParentThreadId) && desiredIds.Add(thread.Id))
                {
                    desired.Add(thread);
                }
            }

            bool selectedIsInScope = IsSolutionScope
                ? selectedThread is { } selectedSolutionThread && BelongsToCurrentSolution(selectedSolutionThread)
                : threadListWorkingDirectories is not null;
            if (selectedIsInScope
                && selectedThread is { } selected
                && string.IsNullOrWhiteSpace(selected.LinkedParentThreadId)
                && desiredIds.Add(selected.Id))
            {
                desired.Insert(0, selected);
            }

            reconcilingHistoryRows = true;
            try
            {
                for (int desiredIndex = 0; desiredIndex < desired.Count; desiredIndex++)
                {
                    ThreadSummary target = desired[desiredIndex];
                    int currentIndex = -1;
                    for (int index = desiredIndex; index < Threads.Count; index++)
                    {
                        if (string.Equals(Threads[index].Id, target.Id, StringComparison.Ordinal))
                        {
                            currentIndex = index;
                            break;
                        }
                    }

                    if (currentIndex < 0)
                    {
                        Threads.Insert(desiredIndex, target);
                        continue;
                    }

                    if (currentIndex != desiredIndex)
                    {
                        Threads.Move(currentIndex, desiredIndex);
                    }

                    if (!GetOrCreateThreadRow(Threads[desiredIndex]).HasSameThreadSummary(target))
                    {
                        Threads[desiredIndex] = target;
                    }
                }

                for (int index = Threads.Count - 1; index >= desired.Count; index--)
                {
                    Threads.RemoveAt(index);
                }
            }
            finally
            {
                reconcilingHistoryRows = false;
                PruneThreadRows();
            }

            OnPropertyChanged(nameof(SelectedThreadRow));
            return filteredCount;
        }
    }
}
