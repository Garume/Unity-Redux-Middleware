#if UNITYREDUXMIDDLEWARE_R3_INTEGRATION
using System;
using R3;
using Action = Unity.AppUI.Redux.Action;
#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
using DispatchTask = Cysharp.Threading.Tasks.UniTask;
#else
using DispatchTask = System.Threading.Tasks.Task;
#endif

namespace UnityReduxMiddleware.Epic
{
    public static class EpicMiddleware
    {
        public static EpicMiddleware<TState, NoDependencies> Default<TState>()
        {
            return new EpicMiddleware<TState, NoDependencies>();
        }

        public static EpicMiddleware<TState, TDependencies> Default<TState, TDependencies>(TDependencies dependencies)
        {
            return new EpicMiddleware<TState, TDependencies>(dependencies);
        }
    }

    public class EpicMiddleware<TState, TDependencies> : IDisposable
    {
        private readonly Subject<Action> _actionSubject = new();
        private readonly TDependencies _dependencies;
        private readonly Subject<Epic<TState, TDependencies>> _epicSubject = new();
        private DisposableBag _disposables;
        private ReactiveProperty<TState> _stateProperty;

        private MiddlewareStore _store;

        internal EpicMiddleware()
        {
        }

        internal EpicMiddleware(TDependencies dependencies)
        {
            _dependencies = dependencies;
        }

        public void Dispose()
        {
            _disposables.Dispose();
            _epicSubject.Dispose();
            _actionSubject.Dispose();
        }

        // Enumerating the concrete dictionary keeps its enumerator on the stack.
        // Preserve the first matching slice even when a reducer replaces its value.
        private TState ReadState()
        {
            foreach (var entry in _store.GetState())
            {
                if (entry.Value is TState state) return state;
            }

            throw new InvalidOperationException("Sequence contains no matching element");
        }

        public MiddlewareDelegate Create()
        {
            return store =>
            {
                if (_store != null) throw new Exception("EpicMiddleware can only be used with one store.");

                _store = store;

                _stateProperty = new ReactiveProperty<TState>(ReadState());
                _stateProperty.AddTo(ref _disposables);

                _epicSubject
                    .Select(this, static (epic, self) =>
                    {
                        var output = epic(self._actionSubject, self._stateProperty, self._dependencies);
                        if (output == null) throw new Exception("Epic must return an observable.");
                        return output;
                    })
                    .Merge()
                    .Subscribe(this, static (action, self) => self._store.Dispatch(action, true))
                    .AddTo(ref _disposables);

                return next => (action, token) =>
                {
                    try
                    {
                        var pending = next(action, token);
                        var awaiter = pending.GetAwaiter();
                        if (!awaiter.IsCompleted) return PublishAfter(pending, action);

                        awaiter.GetResult();
                        Publish(action);
                        return DispatchTask.CompletedTask;
                    }
                    catch (Exception ex)
                    {
                        return MiddlewareStore.Failed(ex);
                    }
                };
            };
        }

        private async DispatchTask PublishAfter(DispatchTask pending, Action action)
        {
            await pending;
            Publish(action);
        }

        private void Publish(Action action)
        {
            _stateProperty.OnNext(ReadState());
            _actionSubject.OnNext(action);
        }

        public void Run(Epic<TState, TDependencies> root)
        {
            _epicSubject.OnNext(root);
        }

        public void Run(Epic<TState> root)
        {
            _epicSubject.OnNext((action, state, _) => root(action, state));
        }
    }
}
#endif