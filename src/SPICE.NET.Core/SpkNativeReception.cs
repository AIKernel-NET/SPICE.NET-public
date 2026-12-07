using System.Collections.Immutable;

namespace SpiceNet.Core;

public sealed partial class SpkKernel
{
    // One dispatch for the initial states, one per light-time iteration, and one for both
    // observer velocity samples. Only the geometries requiring frame conversion go native.
    private void CheckNativeReception(List<SpkQuery> queries, ICspiceSpkProvider? provider,
        bool archived, CancellationToken token, NativeBatchIdentity identity)
    {
        int count = queries.Count;
        var steps = new ReceptionStep[count];
        var states = new SpkState[checked(2 * count)];
        var native = ImmutableArray.CreateBuilder<SpkQuery>();
        var slots = new List<int>();
        for (int i = 0; i < count; i++)
        {
            var q = queries[i];
            Queue(i, q.ObserverNaifId, 0, q.Et);
            Queue(count + i, q.TargetNaifId, q.ObserverNaifId, q.Et);
        }
        Flush();
        for (int i = 0; i < count; i++) steps[i] = new(states[i], states[count + i]);

        int remaining = count;
        for (int pass = 1; remaining > 0; pass++)
        {
            for (int i = 0; i < count; i++)
                if (!steps[i].Complete) Queue(i, queries[i].TargetNaifId, 0, queries[i].Et - steps[i].LightTime);
            Flush();
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (steps[i].Complete) continue;
                var q = queries[i];
                steps[i].Advance(states[i], q.Et - steps[i].LightTime, pass, q.Correction, archived);
                if (steps[i].Complete) remaining--;
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (!steps[i].NeedsAcceleration) continue;
            var q = queries[i];
            Queue(i, q.ObserverNaifId, 0, q.Et - 1);
            Queue(count + i, q.ObserverNaifId, 0, q.Et + 1);
        }
        Flush();
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            steps[i].Finish(steps[i].NeedsAcceleration ? ObserverAcceleration(states[i], states[count + i]) : default);
        }

        void Queue(int slot, int body, int center, double et)
        {
            token.ThrowIfCancellationRequested();
            ValidateTime(et);
            if (CheckNativePath(body, center, et)) states[slot] = Evaluate(body, center, 1, et);
            else
            {
                slots.Add(slot);
                native.Add(new(body, center, 1, et));
            }
        }

        void Flush()
        {
            if (native.Count == 0) return;
            if (provider is null) throw new SpkException("UnsupportedSpkFrame", "An inertial-frame transformation requires a native provider.");
            var result = provider.EvaluateValidated(data, Sha256, native.ToImmutable(), token);
            token.ThrowIfCancellationRequested();
            if (result?.Identity is not { IsValid: true } || result.States.IsDefault || result.States.Length != slots.Count)
                throw new SpkException("InvalidCspiceResult", "The adapter must return all requested geometric states.");
            identity.Observe(result.Identity);
            for (int i = 0; i < slots.Count; i++) states[slots[i]] = Checked(result.States[i]);
            native.Clear();
            slots.Clear();
        }
    }

    internal sealed class NativeBatchIdentity
    {
        private CspiceIdentity? expected;

        internal void Observe(CspiceIdentity actual)
        {
            if (expected != null && (expected.ToolkitVersion != actual.ToolkitVersion ||
                !string.Equals(expected.LibrarySha256, actual.LibrarySha256, StringComparison.OrdinalIgnoreCase)))
                throw new SpkException("ReplayEnvironmentMismatch", "The CSPICE library identity changed within the batch.");
            expected ??= actual;
        }
    }
}
