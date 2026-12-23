#if ENABLE_PROFILER && (!UNITY_WEBGL || UNITY_EDITOR)
using System;
using NUnit.Framework;
using Unity.Profiling;
using UnityReduxMiddleware.Epic;
using UnityReduxMiddleware.Middlewares;
using UnityReduxMiddleware.Tests.Runtime.Utility;
using Action = Unity.AppUI.Redux.Action;
#if UNITYREDUXMIDDLEWARETEST_UNITASK_INTEGRATION
using DispatchTask = Cysharp.Threading.Tasks.UniTask;
#else
using DispatchTask = System.Threading.Tasks.Task;
#endif

namespace UnityReduxMiddleware.Tests.Runtime
{
    [TestFixture]
    public class DispatchAllocationTest
    {
        private const int Warmup = 64;
        private const int Iterations = 1024;

        // GC.GetAllocatedBytesForCurrentThread can always return zero on Unity Mono.
        // Record GC.Alloc events on this thread, with an allocating positive control.
        private static long CountAllocations(System.Action run)
        {
            for (var i = 0; i < Warmup; ++i) run();
            using var recorder = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 1,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread |
                ProfilerRecorderOptions.WrapAroundWhenCapacityReached |
                ProfilerRecorderOptions.SumAllSamplesInFrame);
            Assert.That(recorder.Valid, Is.True);
            recorder.Start();
            for (var i = 0; i < Iterations; ++i) run();
            recorder.Stop();
            return recorder.Count == 0 ? 0 : recorder.GetSample(0).Count;
        }

        private static void Complete(DispatchTask task)
        {
            var awaiter = task.GetAwaiter();
            if (!awaiter.IsCompleted) Assert.Fail("Owner thread dispatch unexpectedly suspended.");
            awaiter.GetResult();
        }

        [Test]
        public void ProfilerDetectsAllocations()
        {
            Assert.That(CountAllocations(() => GC.KeepAlive(new object())), Is.GreaterThanOrEqualTo(Iterations));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(4)]
        [TestCase(8)]
        public void ReusedActionsAndRepeatedTypesDoNotAllocate(int depth)
        {
            using var store = new MiddlewareStore();
            var action = new Action("ping");
            var calls = 0;
            for (var i = 0; i < depth; ++i)
            {
                store.AddMiddleware(_ => next => (a, token) =>
                {
                    calls++;
                    return next(a, token);
                });
            }

            var allocations = CountAllocations(() =>
            {
                store.Dispatch(action);
                store.Dispatch("ping");
                Complete(store.DispatchAsync(action));
                Complete(store.DispatchAsync("pong"));
                store.Dispatch(action, excludeMiddleware: true);
            });
            Assert.That(allocations, Is.Zero);
            Assert.That(calls, Is.EqualTo((Iterations + Warmup) * depth * 4));
        }

        [Test]
        public void TypedCasesSubscribersAndEpicRedispatchDoNotAllocate()
        {
            using var store = new MiddlewareStore();
            using var epic = EpicMiddleware.Default<MockState>();
            var first = new MockState();
            var second = new MockState { Value = 1 };
            var toggle = new Unity.AppUI.Redux.Action<int>("app/toggle", 1);
            var request = new Action("app/request");
            var notifications = 0;
            store.CreateFastSlice("app", first, b => b.Add<int>("toggle",
                (state, a) => state.Value == a.payload ? first : second));
            store.Subscribe<MockState>("app", _ => notifications++);
            store.AddMiddleware(ExceptionMiddleware.Create());
            store.AddMiddleware(epic.Create());
            epic.Run(Epic.Epic.Create<MockState>("app/request", (actions, _) => actions.Dispatch(toggle)));

            var allocations = CountAllocations(() =>
            {
                store.Dispatch(toggle);
                Complete(store.DispatchAsync(request));
            });
            Assert.That(allocations, Is.Zero);
            Assert.That(notifications, Is.EqualTo((Iterations + Warmup) * 3));
            Assert.That(store.GetState<MockState>("app"), Is.SameAs(first));
        }
    }
}
#endif
