using System;
using UnityEngine;
#if UNITYREDUXMIDDLEWARE_UNITASK_INTEGRATION
using DispatchTask = Cysharp.Threading.Tasks.UniTask;
#else
using DispatchTask = System.Threading.Tasks.Task;
#endif

namespace UnityReduxMiddleware.Middlewares
{
    public static class ExceptionMiddleware
    {
        public static MiddlewareDelegate Create()
        {
            return store => next => (action, token) =>
            {
                try
                {
                    var pending = next(action, token);
                    var awaiter = pending.GetAwaiter();
                    if (!awaiter.IsCompleted) return AwaitAndLog(pending);

                    awaiter.GetResult();
                    return DispatchTask.CompletedTask;
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException) Debug.LogError(ex);
                    return MiddlewareStore.Failed(ex);
                }
            };
        }

        private static async DispatchTask AwaitAndLog(DispatchTask pending)
        {
            try
            {
                await pending;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.LogError(ex);
                throw;
            }
        }
    }
}