using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Unity.AppUI.Redux;
using Unity.Profiling;
using UnityReduxMiddleware.Epic;
using UnityReduxMiddleware.Middlewares;
using Action = Unity.AppUI.Redux.Action;

namespace UnityReduxMiddleware.Tests.Runtime
{
    public class DispatchBenchmark
    {
        private static readonly Action Broadcast = new("ping");
        private static readonly Action Ping = new("app/ping");
        private static readonly Action Request = new("app/request");
        private static readonly Unity.AppUI.Redux.Action<int> Payload = new("app/set", 1);
        private static readonly Model On = new(1);
        private static readonly Model Off = new(0);
        private static int _calls;

        private sealed class Model
        {
            internal readonly int Value;
            internal Model(int value) => Value = value;
        }

        // Run old versions' Post callbacks inline so a frame boundary never
        // enters the timing and GetResult does not block the Unity player loop.
        private sealed class InlineContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback callback, object state) => callback(state);
        }

        private static Model Toggle(Model state, Action _) => state == On ? Off : On;

        private static Model ToggleIfSet(Model state, Unity.AppUI.Redux.Action<int> action)
            => state.Value == action.payload ? Off : On;

        private static DispatchDelegate Forward(DispatchDelegate next)
        {
            return (action, token) =>
            {
                _calls++;
                return next(action, token);
            };
        }

        [Test, Explicit("Run on an idle device to compare CPU time and managed allocation counts.")]
        public void MeasureDispatch()
        {
            _calls = 0;
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new InlineContext());
                Measure("Allocation control", () => GC.KeepAlive(new object()));
                using var store = new MiddlewareStore();
                Measure("Bypass", () => store.Dispatch(Broadcast, true));
                Measure("Alternating types", () => store.Dispatch((_calls++ & 1) == 0 ? "ping" : "pong"));
                for (var depth = 0; depth <= 8; ++depth)
                {
                    if (depth > 0) store.AddMiddleware(_ => Forward);
                    if (depth != 0 && depth != 1 && depth != 4 && depth != 8) continue;
                    Measure($"Dispatch {depth}", () => store.Dispatch(Broadcast));
                    Measure($"DispatchAsync {depth}", () => store.DispatchAsync(Broadcast).GetAwaiter().GetResult());
                }

                using var guarded = new MiddlewareStore();
                guarded.AddMiddleware(ExceptionMiddleware.Create());
                Measure("ExceptionMiddleware", () => guarded.Dispatch(Broadcast));
                MeasureSlice(false);
                MeasureSlice(true);
                UnityEngine.Debug.Log($"Dispatch benchmark checksum {_calls}");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        private static void MeasureSlice(bool fast)
        {
            using var store = new MiddlewareStore();
            if (fast)
                store.CreateFastSlice("app", Off, b => b.Add("ping", Toggle).Add<int>("set", ToggleIfSet));
            else
                store.CreateSlice("app", Off, b => b.Add("ping", Toggle).Add<int>("set", ToggleIfSet));

            store.Subscribe<Model>("app", state => _calls += state.Value);
            var label = fast ? "CreateFastSlice" : "CreateSlice";
            Measure(label, () => store.Dispatch(Ping));
            Measure(label + " + Action<int>", () => store.Dispatch(Payload));
            Measure(label + " + type and payload", () => store.Dispatch("app/set", 1));
            using var epic = EpicMiddleware.Default<Model>();
            store.AddMiddleware(epic.Create());
            epic.Run(Epic.Epic.Create<Model>("app/request", (source, _) => source.Dispatch(Ping)));
            Measure(label + " + Epic redispatch", () => store.Dispatch(Request));
        }

        private static void Measure(string label, System.Action operation)
        {
            const int iterations = 20000;
            for (var i = 0; i < 1500; i++) operation();
#if ENABLE_PROFILER && (!UNITY_WEBGL || UNITY_EDITOR)
            using var recorder = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 1,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread |
                ProfilerRecorderOptions.WrapAroundWhenCapacityReached |
                ProfilerRecorderOptions.SumAllSamplesInFrame);
            recorder.Start();
            for (var i = 0; i < 1000; i++) operation();
            recorder.Stop();
            var count = recorder.Count > 0 ? recorder.GetSample(0).Count : 0;
            var allocation = $"{count / 1000.0:F3} alloc/op";
#else
            const string allocation = "unprofiled";
#endif
            var samples = new double[9];
            for (var j = 0; j < samples.Length; j++)
            {
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++) operation();
                var elapsed = Stopwatch.GetTimestamp() - start;
                samples[j] = elapsed * (1e9 / Stopwatch.Frequency) / iterations;
            }

            Array.Sort(samples);
            UnityEngine.Debug.Log($"{label,-36} {samples[samples.Length / 2],8:F1} ns/op  {allocation}");
        }
    }
}
