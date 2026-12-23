using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Action = Unity.AppUI.Redux.Action;
#if UNITYREDUXMIDDLEWARETEST_UNITASK_INTEGRATION
using DispatchTask = Cysharp.Threading.Tasks.UniTask;
#else
using DispatchTask = System.Threading.Tasks.Task;
#endif

namespace UnityReduxMiddleware.Tests.Runtime
{
    [TestFixture]
    public class DispatchPipelineTest
    {
        [Test]
        public async Task ComposesOncePerModeAndRebuildsAfterRegistration()
        {
            using var store = new MiddlewareStore();
            var action = new Action("ping");
            var setups = 0;
            var bindings = 0;
            var calls = 0;
            var added = 0;
            store.AddMiddleware(_ =>
            {
                setups++;
                return next =>
                {
                    bindings++;
                    return (a, token) =>
                    {
                        calls++;
                        return next(a, token);
                    };
                };
            });

            store.Dispatch(action, excludeMiddleware: true);
            Assert.That(bindings, Is.Zero);
            for (var i = 0; i < 5; ++i)
            {
                store.Dispatch(action);
                await store.DispatchAsync(action);
            }

            Assert.That(bindings, Is.EqualTo(2));
            Assert.That(calls, Is.EqualTo(10));
            store.AddMiddleware(_ => next => (a, token) =>
            {
                added++;
                return next(a, token);
            });
            await store.DispatchAsync(action);
            store.Dispatch(action);
            Assert.That(setups, Is.EqualTo(1));
            Assert.That(bindings, Is.EqualTo(4));
            Assert.That(calls, Is.EqualTo(12));
            Assert.That(added, Is.EqualTo(2));
        }

        [Test]
        public void MiddlewareRegisteredWhileBindingRunsOnTheNextDispatch()
        {
            using var store = new MiddlewareStore();
            var added = false;
            var calls = 0;
            store.AddMiddleware(s => next =>
            {
                if (!added)
                {
                    added = true;
                    s.AddMiddleware(_ => tail => (a, token) =>
                    {
                        calls++;
                        return tail(a, token);
                    });
                }
                return next;
            });

            store.Dispatch("first");
            Assert.That(calls, Is.Zero);
            store.Dispatch("second");
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void NestedDispatchAndMultipleNextCallsKeepTheOuterChain()
        {
            using var store = new MiddlewareStore();
            var trace = new List<string>();
            store.AddMiddleware(s => next => (a, token) =>
            {
                trace.Add(a.type);
                if (a.type == "outer")
                {
                    s.Dispatch("nested");
                    next(new Action("replacement"), token);
                }
                return next(a, token);
            });
            store.AddMiddleware(_ => next => (a, token) =>
            {
                trace.Add("received " + a.type);
                return next(a, token);
            });

            store.Dispatch("outer");
            Assert.That(trace, Is.EqualTo(new[]
            {
                "outer", "nested", "received nested", "received replacement", "received outer"
            }));
        }

        [Test]
        public async Task SynchronousDispatchDoesNotWaitForDownstreamWork()
        {
            using var store = new MiddlewareStore();
            var gate = new TaskCompletionSource<bool>();
            var finished = new TaskCompletionSource<bool>();
            var returned = false;
            store.AddMiddleware(_ => next => async (a, token) =>
            {
                await next(a, token);
                returned = true;
            });
            store.AddMiddleware(_ => next => async (a, token) =>
            {
                await gate.Task;
                await next(a, token);
                finished.SetResult(true);
            });

            store.Dispatch("ping");
            Assert.That(returned, Is.True);
            Assert.That(finished.Task.IsCompleted, Is.False);
            gate.SetResult(true);
            await finished.Task;
        }

        [Test]
        public async Task PendingActionUsesOriginalChainWhileNewActionsSeeAddedMiddleware()
        {
            using var store = new MiddlewareStore();
            var gate = new TaskCompletionSource<bool>();
            var trace = new List<string>();
            store.AddMiddleware(_ => next => async (a, token) =>
            {
                if (a.type == "first") await gate.Task;
                await next(a, token);
                trace.Add("after " + a.type);
            });

            var first = store.DispatchAsync("first");
            Assert.That(first.GetAwaiter().IsCompleted, Is.False);
            store.AddMiddleware(_ => next => (a, token) =>
            {
                trace.Add(a.type);
                return next(a, token);
            });
            await store.DispatchAsync("second");
            gate.SetResult(true);
            await first;
            Assert.That(trace, Is.EqualTo(new[] { "second", "after second", "after first" }));
        }

        [Test]
        public void FailedSetupDoesNotPoisonTheStore()
        {
            using var store = new MiddlewareStore();
            var calls = 0;
            store.AddMiddleware(_ => next => (a, token) =>
            {
                calls++;
                return next(a, token);
            });
            store.Dispatch("before");
            Assert.Throws<ArgumentException>(() => store.AddMiddleware(s =>
            {
                s.Dispatch("invalid");
                return next => next;
            }));
            store.Dispatch("after");
            Assert.That(calls, Is.EqualTo(2));
        }

        [Test]
        public void DispatchAsyncReturnsFailuresAndForwardsCancellation()
        {
            using var store = new MiddlewareStore();
            var failure = new InvalidOperationException("expected");
            store.AddMiddleware(_ => next => (a, token) =>
            {
                token.ThrowIfCancellationRequested();
                throw failure;
            });

            var failed = store.DispatchAsync("fail");
            Assert.That(Assert.Throws<InvalidOperationException>(() => failed.GetAwaiter().GetResult()),
                Is.SameAs(failure));
            var token = new CancellationToken(true);
            var canceled = store.DispatchAsync("cancel", token);
            var error = Assert.Catch<OperationCanceledException>(() => canceled.GetAwaiter().GetResult());
            Assert.That(error.CancellationToken, Is.EqualTo(token));
        }

        [Test]
        public async Task ShortCircuitAndDisposeDoNotLeakCachedMiddleware()
        {
            var store = new MiddlewareStore();
            var calls = 0;
            store.AddMiddleware(_ => next => (a, token) =>
            {
                calls++;
                return DispatchTask.CompletedTask;
            });
            store.AddMiddleware(_ => next => (a, token) => throw new Exception("short-circuited"));
            store.Dispatch("a");
            await store.DispatchAsync("b");
            store.Dispose();

            store.AddMiddleware(_ => next => (a, token) => next(a, token));
            store.Dispatch("c");
            await store.DispatchAsync("d");
            Assert.That(calls, Is.EqualTo(2));
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        [Test]
        public async Task WorkerDispatchesReduceOnOwnerThreadAndKeepTheirPayloads()
        {
            using var store = new MiddlewareStore();
            var owner = Environment.CurrentManagedThreadId;
            var wrongThread = false;
            var count = 0;
            store.CreateFastSlice("app", 0, builder => builder.Add<int>("add", (state, action) =>
            {
                if (owner != Environment.CurrentManagedThreadId) wrongThread = true;
                count++;
                return state + action.payload;
            }));
            store.AddMiddleware(_ => next => (a, token) => next(a, token));

            var pending = new Task[32];
            for (var i = 0; i < pending.Length; i++)
            {
                var value = i + 1;
                pending[i] = Task.Run(async () => await store.DispatchAsync("app/add", value));
            }

            await Task.WhenAll(pending);
            Assert.That(wrongThread, Is.False);
            Assert.That(count, Is.EqualTo(32));
            Assert.That(store.GetState<int>("app"), Is.EqualTo(528));
        }
#endif
    }
}
