#if UNITYREDUXMIDDLEWARE_R3_INTEGRATION
using System;
using UnityReduxMiddleware.Collections;

namespace UnityReduxMiddleware.Epic
{
    public ref struct EpicBuilder<TState>
    {
        private SimpleListCore<Epic<TState>> _epics;

        public void Add(Epic<TState> epic)
        {
            if (epic == null) throw new ArgumentNullException(nameof(epic));
            _epics.Add(epic);
        }

        public Epic<TState> Build()
        {
            if (_epics.Count == 0) throw new InvalidOperationException("No epics added.");
            return Epic.Combine<TState>(_epics.AsMemory());
        }
    }

    public ref struct EpicBuilder<TState, TDependencies>
    {
        private SimpleListCore<Epic<TState, TDependencies>> _epics;

        public void Add(Epic<TState, TDependencies> epic)
        {
            if (epic == null) throw new ArgumentNullException(nameof(epic));
            _epics.Add(epic);
        }

        public Epic<TState, TDependencies> Build()
        {
            if (_epics.Count == 0) throw new InvalidOperationException("No epics added.");
            return Epic.Combine<TState, TDependencies>(_epics.AsMemory());
        }
    }
}
#endif