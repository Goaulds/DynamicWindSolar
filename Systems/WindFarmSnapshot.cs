using System.Collections.Generic;

namespace DynamicWindSolar.Systems
{
    internal sealed class WindFarmSnapshot<TEntity, TInput>
    {
        private Dictionary<TEntity, TInput> m_Current = new();
        private Dictionary<TEntity, TInput> m_Next = new();

        internal uint Revision { get; private set; }
        internal bool Ready { get; private set; }
        internal int Count => m_Current.Count;
        internal IEnumerable<TInput> Inputs => m_Current.Values;

        internal void Begin() => m_Next.Clear();

        internal void Read(TEntity entity, TInput input) => m_Next[entity] = input;

        internal void Publish()
        {
            Ready = true;
            if (m_Current.Count == m_Next.Count && HasSameInputs())
                return;
            (m_Current, m_Next) = (m_Next, m_Current);
            Revision++;
        }

        private bool HasSameInputs()
        {
            var comparer = EqualityComparer<TInput>.Default;
            foreach (var entry in m_Next)
                if (!m_Current.TryGetValue(entry.Key, out var current) || !comparer.Equals(current, entry.Value))
                    return false;
            return true;
        }

        internal void Clear()
        {
            if (m_Current.Count != 0)
                Revision++;
            m_Current.Clear();
            m_Next.Clear();
            Ready = false;
        }
    }
}
