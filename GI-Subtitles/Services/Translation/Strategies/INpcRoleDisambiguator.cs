using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Translation.Strategies
{
    /// <summary>
    /// Different speakers can share a line's content hash.
    /// Use conversation context to recover the right chain.
    /// </summary>
    public interface INpcRoleDisambiguator
    {
        /// <summary>
        /// Return one of the supplied candidates.
        /// Use the first if neither context nor name resolves the tie.
        /// </summary>
        long Disambiguate(IReadOnlyList<long> candidateIds, string detectedNpcName, IDialogueGraphAccessor graph);
    }

    public sealed class NpcNameDisambiguator : INpcRoleDisambiguator
    {
        // Match the chain cache's five-level lookahead.
        private const int LookaheadLevels = 5;

        public long Disambiguate(IReadOnlyList<long> candidateIds, string detectedNpcName, IDialogueGraphAccessor graph)
        {
            if (candidateIds == null || candidateIds.Count == 0)
                return 0;
            if (candidateIds.Count == 1)
                return candidateIds[0];
            if (graph == null)
                return candidateIds[0];

            long activeId = graph.ActiveDialogId;
            if (activeId != 0 && graph.TryGetNode(activeId, out var activeNode))
            {
                var candidateSet = new HashSet<long>(candidateIds);
                var frontier = new List<long>(activeNode.NextDialogIds ?? Array.Empty<long>());

                for (int level = 0; level < LookaheadLevels && frontier.Count > 0; level++)
                {
                    foreach (long fid in frontier)
                    {
                        if (candidateSet.Contains(fid))
                            return fid;
                    }
                    var nextFrontier = new List<long>();
                    foreach (long fid in frontier)
                    {
                        if (graph.TryGetNode(fid, out var fNode) && fNode.NextDialogIds != null)
                        {
                            foreach (long nid in fNode.NextDialogIds)
                                nextFrontier.Add(nid);
                        }
                    }
                    frontier = nextFrontier;
                }
            }

            if (!string.IsNullOrEmpty(detectedNpcName))
            {
                string normNpc = detectedNpcName.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(normNpc))
                {
                    foreach (long id in candidateIds)
                    {
                        if (!graph.TryGetNode(id, out var node)) continue;
                        string roleId = node.RoleId;
                        if (string.IsNullOrEmpty(roleId)) continue;
                        if (!graph.TryGetNpcName(roleId, out var name) || string.IsNullOrEmpty(name))
                            continue;

                        string nameLower = name.ToLowerInvariant();
                        if (nameLower.Contains(normNpc) || normNpc.Contains(nameLower))
                            return id;
                    }
                }
            }

            return candidateIds[0];
        }
    }
}
