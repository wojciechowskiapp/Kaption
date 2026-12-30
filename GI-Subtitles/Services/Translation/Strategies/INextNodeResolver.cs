using System;

namespace GI_Subtitles.Services.Translation.Strategies
{
    public interface INextNodeResolver
    {
        /// <summary>A terminal node must return an empty array, never null.</summary>
        long[] Resolve(long nodeId, IDialogueGraphAccessor graph);
    }

    public sealed class GraphNextResolver : INextNodeResolver
    {
        public long[] Resolve(long nodeId, IDialogueGraphAccessor graph)
        {
            if (graph == null) return Array.Empty<long>();
            return graph.TryGetNode(nodeId, out var node) && node.NextDialogIds != null
                ? node.NextDialogIds
                : Array.Empty<long>();
        }
    }
}
