using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using Fixer33.Perception.Vision;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// A sink that passes every stimulus on to several sinks, in the order they were added (awareness and memory on one viewer). Nothing is allocated
    /// when it receives; a sink may remove itself or another sink while it is called (no sink is called twice for one stimulus).
    /// </summary>
    public sealed class StimulusTee : IStimulusSink
    {
        private readonly List<IStimulusSink> _sinks = new(4);

        public int Count => _sinks.Count;

        public bool Contains(IStimulusSink sink) => _sinks.Contains(sink);

        public void Add(IStimulusSink sink)
        {
            if (sink != null && sink != (IStimulusSink)this && !_sinks.Contains(sink))
                _sinks.Add(sink);
        }

        public bool Remove(IStimulusSink sink) => _sinks.Remove(sink);

        public IStimulusSink this[int index] => _sinks[index];

        public void Receive(in Stimulus stimulus)
        {
            for (int i = 0; i < _sinks.Count; i++)
            {
                IStimulusSink sink = _sinks[i];
                sink.Receive(in stimulus);
                if (i < _sinks.Count && ReferenceEquals(_sinks[i], sink))
                    continue; // nothing before it was removed (a sink after it may have been: it is simply not called)
                int moved = _sinks.IndexOf(sink);
                i = moved >= 0 ? moved : i - 1; // a sink before it was removed, or it removed itself: the next one is not skipped or called twice
            }
        }
    }

    /// <summary>
    /// Plugs sinks into a viewer's or listener's single <c>Sink</c> without replacing what is there: a second sink makes a <see cref="StimulusTee"/>,
    /// unplugging the next-to-last unwraps it again. Components that listen to stimuli (<see cref="PerceptionAwareness"/>, <see cref="StimulusMemory"/>) use it.
    /// </summary>
    public static class StimulusSinks
    {
        public static void Plug(VisionViewer viewer, IStimulusSink sink)
        {
            if (viewer != null && sink != null)
                viewer.Sink = Plug(viewer.Sink, sink);
        }

        public static void Plug(NoiseListener listener, IStimulusSink sink)
        {
            if (listener != null && sink != null)
                listener.Sink = Plug(listener.Sink, sink);
        }

        public static void Unplug(VisionViewer viewer, IStimulusSink sink)
        {
            if (viewer != null && sink != null)
                viewer.Sink = Unplug(viewer.Sink, sink);
        }

        public static void Unplug(NoiseListener listener, IStimulusSink sink)
        {
            if (listener != null && sink != null)
                listener.Sink = Unplug(listener.Sink, sink);
        }

        /// <summary>True when <paramref name="sink"/> is the sink or one of the tee's.</summary>
        public static bool IsPlugged(IStimulusSink current, IStimulusSink sink) =>
            ReferenceEquals(current, sink) || (current is StimulusTee tee && tee.Contains(sink));

        private static IStimulusSink Plug(IStimulusSink current, IStimulusSink sink)
        {
            if (current == null)
                return sink;
            if (ReferenceEquals(current, sink))
                return current;
            if (current is StimulusTee tee)
            {
                tee.Add(sink);
                return tee;
            }

            var made = new StimulusTee();
            made.Add(current);
            made.Add(sink);
            return made;
        }

        private static IStimulusSink Unplug(IStimulusSink current, IStimulusSink sink)
        {
            if (ReferenceEquals(current, sink))
                return null;
            if (current is StimulusTee tee && tee.Remove(sink))
            {
                if (tee.Count == 0)
                    return null;
                if (tee.Count == 1)
                    return tee[0];
            }

            return current;
        }
    }
}
