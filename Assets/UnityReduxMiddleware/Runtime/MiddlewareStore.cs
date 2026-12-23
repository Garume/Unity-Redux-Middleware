using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Unity.AppUI.Redux;
using UnityReduxMiddleware.Collections;
using Action = Unity.AppUI.Redux.Action;
#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
using Cysharp.Threading.Tasks;
using DispatchTask = Cysharp.Threading.Tasks.UniTask;
#else
using System.Threading.Tasks;
using DispatchTask = System.Threading.Tasks.Task;
#endif

namespace UnityReduxMiddleware
{
    public delegate Func<DispatchDelegate, DispatchDelegate> MiddlewareDelegate(MiddlewareStore store);

    public delegate DispatchTask DispatchDelegate(Action action, CancellationToken token = default);

    public sealed class MiddlewareStore : IDisposable
    {
        private readonly SynchronizationContext _mainThreadContext = SynchronizationContext.Current;
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
        private readonly Store _store = new();
        private FastSlices _fastSlices;
        private SimpleListCore<Func<DispatchDelegate, DispatchDelegate>> _middlewares;
        private volatile DispatchDelegate _dispatch;
        private volatile DispatchDelegate _dispatchAsync;
        private int _middlewareVersion;

        // This guard only detects reentrancy on the thread doing setup. The
        // volatile delegates above publish completed pipelines to other threads.
        private int _setupThreadId;
        private Action[] _plainActions;
        private int _actionSlot = -1;

        public void Dispose()
        {
            lock (_store)
            {
                _middlewares.Clear();
                InvalidatePipelines();
                Volatile.Write(ref _plainActions, null);
                _actionSlot = -1;
            }
        }

        public void AddMiddleware(MiddlewareDelegate middleware)
        {
            if (middleware == null) throw new ArgumentNullException(nameof(middleware));
            lock (_store)
            {
                var previous = _setupThreadId;
                _setupThreadId = Environment.CurrentManagedThreadId;
                try
                {
                    _middlewares.Add(middleware(this));
                    InvalidatePipelines();
                }
                finally
                {
                    _setupThreadId = previous;
                }
            }
        }

        public Slice<TState> CreateSlice<TState>(
            string sliceName,
            TState initialState, System.Action<SliceReducerSwitchBuilder<TState>> reducers,
            System.Action<ReducerSwitchBuilder<TState>> extraReducers = null)
        {
            return _store.CreateSlice(sliceName, initialState, reducers, extraReducers);
        }

        /// <summary>
        /// Creates an App UI slice with a direct dispatch path for named cases.
        /// Use CreateSlice when matchers or extra reducers are required.
        /// </summary>
        public Slice<TState> CreateFastSlice<TState>(string sliceName, TState initialState,
            System.Action<FastSliceBuilder<TState>> reducers)
        {
            _fastSlices ??= new FastSlices();
            return _fastSlices.Create(_store, sliceName, initialState, reducers);
        }

        public TState GetState<TState>(string name)
        {
            if (_store.GetState().TryGetValue(name, out var state)) return (TState)state;
            // Keep App UI's error for a missing slice.
            return _store.GetState<TState>(name);
        }

        public Dictionary<string, object> GetState()
        {
            return _store.GetState();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ThrowIfDuringSetupMiddleware()
        {
            if (_setupThreadId != 0 && _setupThreadId == Environment.CurrentManagedThreadId)
                throw new ArgumentException("Dispatching actions during middleware setup is not allowed.");
        }

        private void InvalidatePipelines()
        {
            _middlewareVersion++;
            _dispatch = _dispatchAsync = null;
        }

        // Compose once per mode. A running dispatch keeps its own immutable 'next'
        // chain even if a middleware adds another middleware or dispatches recursively.
        private DispatchDelegate BuildPipeline(bool asynchronous)
        {
            lock (_store)
            {
                var next = asynchronous ? _dispatchAsync : _dispatch;
                if (next != null) return next;

                _setupThreadId = Environment.CurrentManagedThreadId;
                try
                {
                    next = asynchronous ? DispatchOnOwnerThread : DispatchToStore;
                    var version = _middlewareVersion;
                    var middlewares = _middlewares.AsSpan();
                    for (var i = middlewares.Length - 1; i >= 0; --i)
                    {
                        next = middlewares[i](next);
                        if (!asynchronous && i > 0)
                            next = WithoutWaiting(next);
                    }

                    // A binding factory is user code and can register another
                    // middleware. Never publish a chain from before that change.
                    if (version != _middlewareVersion) return next;
                    if (asynchronous)
                        _dispatchAsync = next;
                    else
                        _dispatch = next;
                    return next;
                }
                finally
                {
                    _setupThreadId = 0;
                }
            }
        }

        // The synchronous API has always returned a completed task to the
        // preceding middleware, even if a downstream handler is still pending.
        private static DispatchDelegate WithoutWaiting(DispatchDelegate dispatch)
        {
            return (action, token) =>
            {
                InvokeSynchronously(dispatch, action);
                return DispatchTask.CompletedTask;
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InvokeSynchronously(DispatchDelegate dispatch, Action action)
        {
#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
            // Consume the result once so a suspended UniTask can return its
            // state machine to the pool when it completes.
            var task = dispatch(action);
            if (task.Status == UniTaskStatus.Succeeded)
                task.GetAwaiter().GetResult();
            else
                task.Forget();
#else
            _ = dispatch(action);
#endif
        }

        public void Dispatch(Action action, bool excludeMiddleware = false)
        {
            ThrowIfDuringSetupMiddleware();
            if (excludeMiddleware || _middlewares.Count == 0)
            {
                Reduce(action);
                return;
            }

            InvokeSynchronously(_dispatch ?? BuildPipeline(false), action);
        }

        public void Dispatch(string actionType, bool excludeMiddleware = false)
        {
            Dispatch(GetAction(actionType), excludeMiddleware);
        }

        public void Dispatch<T>(string actionType, T payload, bool excludeMiddleware = false)
        {
            Dispatch(new Unity.AppUI.Redux.Action<T>(actionType, payload), excludeMiddleware);
        }

        // Only payload-free App UI actions are shared. A small ring keeps a hot
        // set of types without permanently retaining arbitrary strings or payloads.
        private Action GetAction(string type)
        {
            var cache = Volatile.Read(ref _plainActions);
            if (cache == null)
            {
                var empty = new Action[8];
                cache = Interlocked.CompareExchange(ref _plainActions, empty, null) ?? empty;
            }

            for (var i = 0; i < cache.Length; ++i)
            {
                var cached = Volatile.Read(ref cache[i]);
                if (cached is not null && cached.type == type) return cached;
            }

            var action = new Action(type);
            var slot = Interlocked.Increment(ref _actionSlot) & (cache.Length - 1);
            Volatile.Write(ref cache[slot], action);
            return action;
        }

        public DispatchTask DispatchAsync(Action action, CancellationToken token = default)
        {
            try
            {
                ThrowIfDuringSetupMiddleware();
                if (_middlewares.Count == 0)
                    return DispatchOnOwnerThread(action, token);

                var dispatch = _dispatchAsync ?? BuildPipeline(true);
                return dispatch(action, token);
            }
            catch (Exception ex)
            {
                // Keep synchronous middleware failures observable through the returned task.
                return Failed(ex);
            }
        }

        public DispatchTask DispatchAsync(string actionType, CancellationToken token = default)
        {
            return DispatchAsync(GetAction(actionType), token);
        }

        public DispatchTask DispatchAsync<T>(string actionType, T payload, CancellationToken token = default)
        {
            return DispatchAsync(new Unity.AppUI.Redux.Action<T>(actionType, payload), token);
        }

        private DispatchTask DispatchToStore(Action action, CancellationToken token)
        {
            Reduce(action);
            return DispatchTask.CompletedTask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Reduce(Action action)
        {
            if (_fastSlices == null || !_fastSlices.TryDispatch(_store, action))
                _store.Dispatch(action);
        }

        private DispatchTask DispatchOnOwnerThread(Action action, CancellationToken token)
        {
            if (Environment.CurrentManagedThreadId == _ownerThreadId)
                return DispatchToStore(action, token);

            if (_mainThreadContext == null)
                throw new InvalidOperationException("Cross-thread dispatch requires a synchronization context on the store's creating thread.");

#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
            return PostDispatch(action);
#else
            var pending = new PostedDispatch(this, action);
            _mainThreadContext.Post(PostedDispatch.Execute, pending);
            return pending.Task;
#endif
        }

        internal static DispatchTask Failed(Exception ex)
        {
#if !UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
            if (ex is OperationCanceledException canceled)
            {
                var source = new TaskCompletionSource<bool>();
                source.TrySetCanceled(canceled.CancellationToken);
                return source.Task;
            }
#endif
            return DispatchTask.FromException(ex);
        }

#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
        private async DispatchTask PostDispatch(Action action)
        {
            await DispatchTask.SwitchToSynchronizationContext(_mainThreadContext);
            Reduce(action);
        }
#else
        // Pass the operation as Post's state instead of allocating a capturing delegate.
        private sealed class PostedDispatch : TaskCompletionSource<bool>
        {
            internal static readonly SendOrPostCallback Execute = state => ((PostedDispatch)state).Run();
            private readonly MiddlewareStore _owner;
            private readonly Action _action;

            internal PostedDispatch(MiddlewareStore owner, Action action)
            {
                _owner = owner;
                _action = action;
            }

            private void Run()
            {
                try
                {
                    _owner.Reduce(_action);
                    TrySetResult(true);
                }
                catch (OperationCanceledException ex)
                {
                    TrySetCanceled(ex.CancellationToken);
                }
                catch (Exception ex)
                {
                    TrySetException(ex);
                }
            }
        }
#endif

        public Unsubscriber Subscribe<TState>(string name, System.Action<TState> listener)
        {
            if (_fastSlices?.Contains(name) == true || !_store.GetState().ContainsKey(name))
                return SubscribeToLatest(name, listener);
            return _store.Subscribe(name, listener);
        }

        private Unsubscriber SubscribeToLatest<TState>(string name, System.Action<TState> listener)
        {
            // NotifyStateChanged snapshots the value once, whereas App UI's
            // Dispatch reads it for each listener. A previous listener may
            // already have dispatched another action for this slice.
            var states = _store.GetState();
            return _store.Subscribe<object>(name, _ => listener((TState)states[name]));
        }

        public void NotifyStateChanged(string name)
        {
            _store.NotifyStateChanged(name);
        }
    }
}