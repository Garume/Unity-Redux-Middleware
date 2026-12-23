using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using R3;
using Unity.AppUI.Redux;
using UnityReduxMiddleware.Epic;
using UnityReduxMiddleware.Middlewares;
using UnityReduxMiddleware.Tests.Runtime.Utility;
using Action = Unity.AppUI.Redux.Action;

namespace UnityReduxMiddleware.Tests.Runtime
{
    [TestFixture]
    public class FastSliceTest
    {
        private static int Double(int state, Action action) => state * 2;
        private static int Add(int state, Unity.AppUI.Redux.Action<int> action) => state + action.payload;

        [Test]
        public async Task AllCaseOverloadsUseAppUIActionCreatorsAndShareState()
        {
            using var store = new MiddlewareStore();
            var states = store.GetState();
            var slice = store.CreateFastSlice("app", 1, builder => builder
                .Add(Double)
                .Add<int>(Add)
                .Add("app/reset", (_, _) => 0)
                .Add<int>("set", (_, a) => a.payload));
            var changes = new List<int>();
            var unsubscribe = store.Subscribe<int>("app", changes.Add);

            var add = (ActionCreator<int>)slice.actionCreators["app/Add"];
            store.Dispatch(add.Invoke(4));
            await store.DispatchAsync(slice.actionCreators["app/Double"].Invoke());
            store.Dispatch("app/reset", excludeMiddleware: true);
            await store.DispatchAsync("app/set", 42);
            Assert.That(unsubscribe(), Is.True);
            store.Dispatch("app/Double");

            Assert.That(slice.initialState, Is.EqualTo(1));
            Assert.That(changes, Is.EqualTo(new[] { 5, 10, 0, 42 }));
            Assert.That(states["app"], Is.EqualTo(84));
            Assert.That(store.GetState<int>("app"), Is.EqualTo(84));
        }

        [Test]
        public void UnmatchedActionsNotifyOnlyTheirSliceAndBroadcastNotifiesAll()
        {
            using var store = new MiddlewareStore();
            var changes = new List<string>();
            store.CreateFastSlice("app", "a", _ => { });
            store.CreateFastSlice("app2", "b", _ => { });
            store.Subscribe<string>("app", changes.Add);
            store.Subscribe<string>("app2", changes.Add);
            store.Dispatch("app2/unknown");
            store.Dispatch("app/nested/request");
            store.Dispatch("broadcast");
            Assert.Throws<ArgumentException>(() => store.Dispatch("missing/request"));
            Assert.That(changes, Is.EqualTo(new[] { "b", "a", "a", "b" }));
        }

        [Test]
        public void LaterListenersSeeTheLatestStateAfterNestedDispatch()
        {
            using var store = new MiddlewareStore();
            var before = new List<int>();
            var after = new List<int>();
            store.Subscribe<int>("app", state =>
            {
                if (state == 1) store.Dispatch("app/next");
            });
            store.Subscribe<int>("app", before.Add);
            store.CreateFastSlice("app", 0, b => b.Add("next", (s, _) => s + 1));
            store.Subscribe<int>("app", after.Add);
            store.Dispatch("app/next");
            Assert.That(before, Is.EqualTo(new[] { 2, 2 }));
            Assert.That(after, Is.EqualTo(new[] { 2, 2 }));
        }

        [Test]
        public void RegularExtraReducersAndFastCasesCanCoexist()
        {
            using var store = new MiddlewareStore();
            var changes = new List<int>();
            store.CreateFastSlice("fast", 1, builder => builder.Add(Double));
            store.CreateSlice("regular", 10, builder => builder.Add(Double),
                extra => extra.AddCase(Store.CreateAction("broadcast"), (state, _) => state + 1));
            store.Subscribe<int>("fast", changes.Add);
            store.Subscribe<int>("regular", changes.Add);
            store.Dispatch("fast/Double");
            store.Dispatch("regular/Double");
            store.Dispatch("broadcast");
            Assert.That(changes, Is.EqualTo(new[] { 2, 20, 2, 21 }));
        }

        [Test]
        public void NullStateFallsBackToInitialStateAndFailuresDoNotCommit()
        {
            using var store = new MiddlewareStore();
            store.CreateFastSlice("app", "initial", builder => builder
                .Add("clear", (_, _) => null)
                .Add("append", (s, _) => s + "!")
                .Add("fail", (_, _) => throw new InvalidOperationException()));
            var changes = new List<string>();
            store.Subscribe<string>("app", changes.Add);
            store.Dispatch("app/clear");
            store.Dispatch("app/append");
            Assert.Throws<InvalidOperationException>(() => store.Dispatch("app/fail"));
            Assert.That(changes, Is.EqualTo(new[] { null, "initial!" }));
            Assert.That(store.GetState<string>("app"), Is.EqualTo("initial!"));
        }

        [Test]
        public async Task EpicWaitsForDownstreamAndDoesNotPublishCanceledActions()
        {
            using var store = new MiddlewareStore();
            using var epic = EpicMiddleware.Default<MockState>();
            var gate = new TaskCompletionSource<bool>();
            var seen = 0;
            store.CreateFastSlice("app", new MockState(), _ => { });
            store.AddMiddleware(ExceptionMiddleware.Create());
            store.AddMiddleware(epic.Create());
            store.AddMiddleware(_ => next => async (action, token) =>
            {
                await gate.Task;
                await next(action, token);
            });
            epic.Run(Epic.Epic.Create<MockState>((actions, _) =>
                actions.Where(_ => { seen++; return false; })));

            var first = store.DispatchAsync("app/request");
            Assert.That(seen, Is.Zero);
            gate.SetResult(true);
            await first;
            Assert.That(seen, Is.EqualTo(1));

            gate = new TaskCompletionSource<bool>();
            var canceled = store.DispatchAsync("app/request");
            gate.SetCanceled();
            try
            {
                await canceled;
                Assert.Fail("Cancellation did not reach the caller.");
            }
            catch (OperationCanceledException)
            {
                Assert.That(seen, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task EpicReadsUpdatedStateAndRedispatchBypassesTheChain()
        {
            using var store = new MiddlewareStore();
            using var epic = EpicMiddleware.Default<MockState>();
            store.CreateFastSlice("different", "value", _ => { });
            store.CreateFastSlice("app", new MockState(), b => b
                .Add("step", (state, _) => new MockState { Value = state.Value + 1 })
                .Add<int>("apply", (_, a) => new MockState { Value = a.payload }));
            var calls = 0;
            store.AddMiddleware(_ => next => (a, token) =>
            {
                calls++;
                return next(a, token);
            });
            store.AddMiddleware(epic.Create());
            epic.Run(Epic.Epic.Create<MockState>("app/step", (source, state) =>
                source.Select(_ =>
                    (Action)new Unity.AppUI.Redux.Action<int>("app/apply", state.CurrentValue.Value * 2))));

            store.Dispatch("app/step");
            await store.DispatchAsync("app/step");
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(store.GetState<MockState>("app").Value, Is.EqualTo(6));
        }
    }
}
