using SpiceNet.Core;

internal static class PrefetchChecks
{
    internal static void Run()
    {
        foreach (bool littleEndian in new[] { true, false })
        {
            var kernel = SpkKernel.Open(SpkChecks.Fixture(littleEndian));
            var first = kernel.Segments[0];
            // The fixture's first Type 2 segment has two 14-word records spanning [-4,0] and [0,4].
            CheckOffset(3, 1, -4, first.FirstAddress);
            CheckOffset(3, 1, -0.125, first.FirstAddress);
            CheckOffset(3, 1, 0, first.FirstAddress + 14);
            CheckOffset(3, 1, 4, first.FirstAddress + 14);
            CheckOffset(3, 1, 1.5, kernel.Segments[3].FirstAddress); // Higher-priority overlapping segment.
            CheckOffset(301, 1, 2, kernel.Segments[1].FirstAddress); // Type 3.
            CheckOffset(399, 17, 0, null);
            CheckOffset(999, 1, 0, null);
            CheckOffset(3, 1, Math.BitIncrement(4d), null);

            foreach (var query in new SpkQuery[] { new(301, 399, 1, 2), new(399, 301, 1, 2),
                         new(301, 301, 1, 2), new(999, 0, 1, 20), new(301, 399, 0, 2), new(301, 399, 1, double.NaN) })
                kernel.Prefetch(query);

            void CheckOffset(int body, int frame, double et, int? word)
            {
                int expected = word.HasValue ? (word.Value - 1) * sizeof(double) : -1;
                int actual = kernel.PrefetchRecordOffset(body, frame, et);
                if (actual != expected)
                    throw new InvalidDataException($"Unexpected hint offset for body {body} at ET {et:R}: {actual}, expected {expected}.");
            }
        }
    }
}
