using System;
using System.Collections.Generic;
using Unity.AppUI.Redux;
using Action = Unity.AppUI.Redux.Action;

namespace UnityReduxMiddleware
{
    /// <summary>
    /// Registers ordinary App UI slice cases and keeps their strongly typed calls
    /// available for dispatch without reflection or temporary lists.
    /// </summary>
    public sealed class FastSliceBuilder<TState>
    {
        private readonly SliceReducerSwitchBuilder<TState> _builder;
        private readonly List<Reducer> _cases;

        internal FastSliceBuilder(SliceReducerSwitchBuilder<TState> builder, List<Reducer> cases)
        {
            _builder = builder;
            _cases = cases;
        }

        public string name => _builder.name;

        public FastSliceBuilder<TState> Add(string actionType, CaseReducer<TState> reducer)
        {
            _builder.Add(actionType, reducer);
            return Register(reducer);
        }

        public FastSliceBuilder<TState> Add(CaseReducer<TState> reducer)
        {
            _builder.Add(reducer);
            return Register(reducer);
        }

        public FastSliceBuilder<TState> Add<T>(string actionType, CaseReducer<T, TState> reducer)
        {
            _builder.Add(actionType, reducer);
            return Register(reducer);
        }

        public FastSliceBuilder<TState> Add<T>(CaseReducer<T, TState> reducer)
        {
            _builder.Add(reducer);
            return Register(reducer);
        }

        private FastSliceBuilder<TState> Register(CaseReducer<TState> reducer)
        {
            _cases.Add((state, action) => reducer((TState)state, action));
            return this;
        }

        private FastSliceBuilder<TState> Register<T>(CaseReducer<T, TState> reducer)
        {
            _cases.Add((state, action) => reducer((TState)state, (Unity.AppUI.Redux.Action<T>)action));
            return this;
        }
    }

    internal sealed class FastSlices
    {
        private readonly Dictionary<string, Entry> _cases = new();
        private readonly List<Entry> _slices = new();

        internal bool Contains(string name)
        {
            foreach (var slice in _slices)
                if (slice.Name == name) return true;
            return false;
        }

        internal Slice<TState> Create<TState>(Store store, string name, TState initialState,
            System.Action<FastSliceBuilder<TState>> reducers)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (name.Contains('/')) throw new ArgumentException("Slice names cannot contain '/'.", nameof(name));
            if (reducers == null) throw new ArgumentNullException(nameof(reducers));

            var cases = new List<Reducer>();
            var slice = store.CreateSlice(name, initialState,
                builder => reducers(new FastSliceBuilder<TState>(builder, cases)));

            // App UI 1.0.6 pairs its generated action creators with reducers in
            // registration order. Reuse the exact keys, including inferred names.
            var index = 0;
            foreach (var type in slice.actionCreators.Keys)
                _cases.Add(type, new Entry(name, initialState, cases[index++]));

            _slices.Add(new Entry(name, initialState, null));
            return slice;
        }

        internal bool TryDispatch(Store store, Action action)
        {
            var type = action.type;
            if (_cases.TryGetValue(type, out var entry))
            {
                entry.Dispatch(store, action);
                return true;
            }

            // App UI also notifies listeners for unmatched actions. Avoid making
            // a substring for request actions handled only by an Epic.
            var slash = type.IndexOf('/');
            if (slash >= 0)
            {
                var name = type.AsSpan(0, slash);
                foreach (var slice in _slices)
                {
                    if (!name.SequenceEqual(slice.Name.AsSpan())) continue;
                    slice.Dispatch(store, action);
                    return true;
                }
                return false;
            }

            // A broadcast can match extraReducers on a regular slice. Let App UI
            // handle the entire broadcast in that case to preserve ordering.
            if (_slices.Count != store.GetState().Count) return false;
            foreach (var slice in _slices)
                slice.Dispatch(store, action);
            return true;
        }

        private readonly struct Entry
        {
            internal readonly string Name;
            private readonly object _initialState;
            private readonly Reducer _reduce;

            internal Entry(string name, object initialState, Reducer reduce)
            {
                Name = name;
                _initialState = initialState;
                _reduce = reduce;
            }

            internal void Dispatch(Store store, Action action)
            {
                var states = store.GetState();
                var current = states[Name];
                var state = current ?? _initialState;
                var next = _reduce == null ? state : _reduce(state, action);
                if (!ReferenceEquals(current, next)) states[Name] = next;
                store.NotifyStateChanged(Name);
            }
        }
    }
}
