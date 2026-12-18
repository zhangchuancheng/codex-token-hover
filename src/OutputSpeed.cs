namespace CodexUsageOverlay
{
    // One log's numeric state. A refresh or restart may fall between any two events.
    internal sealed class OutputSpeed
    {
        public long Boundary, FirstItem, Tokens, Milliseconds;
        public long PreviousTokens, PreviousMs, OlderTokens, OlderMs;
        public long Updated, CompletedAt;
        public double Rate, CompletedRate;

        internal OutputSpeed Copy() { return (OutputSpeed)MemberwiseClone(); }

        internal void Begin(long now)
        {
            Finish(false);
            Boundary = now;
        }

        internal void Item(long start)
        {
            if (start >= Boundary && (FirstItem == 0 || start < FirstItem)) FirstItem = start;
        }

        internal void Sample(long now, long? output)
        {
            // The first reasoning/message item excludes most tool and initial wait time.
            // Older logs may only have a task start or the previous snapshot.
            long start = FirstItem > 0 ? FirstItem : Boundary;
            FirstItem = 0;
            if (now <= Boundary) return;
            Boundary = now;
            if (start <= 0 || now <= start || !(output > 0)) return;

            long elapsed = now - start;
            long count = output.Value; // Includes reasoning already.
            Tokens += count;
            Milliseconds += elapsed;
            Updated = now;
            // Weight by generation time, so a tiny chunk can't dominate the average.
            Rate = 1000d * (count + PreviousTokens + OlderTokens) / (elapsed + PreviousMs + OlderMs);
            OlderTokens = PreviousTokens;
            OlderMs = PreviousMs;
            PreviousTokens = count;
            PreviousMs = elapsed;
        }

        internal void Finish(bool completed)
        {
            if (completed && Milliseconds > 0)
            {
                CompletedRate = 1000d * Tokens / Milliseconds;
                CompletedAt = Updated;
            }
            Rate = CompletedRate;
            Updated = CompletedAt;
            Tokens = Milliseconds = Boundary = FirstItem = 0;
            PreviousTokens = PreviousMs = OlderTokens = OlderMs = 0;
        }
    }
}
