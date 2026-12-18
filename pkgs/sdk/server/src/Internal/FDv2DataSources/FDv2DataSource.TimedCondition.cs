using System;
using System.Threading;
using System.Threading.Tasks;

namespace LaunchDarkly.Sdk.Server.Internal.FDv2DataSources
{
    internal static partial class FDv2DataSource
    {
        /// <summary>
        /// A condition that is met when it stays armed for its timeout.
        /// </summary>
        /// <remarks>
        /// The owner must hold the lock object when it calls <see cref="Arm()"/> or <see cref="Disarm"/>. When the
        /// condition is met, the callback runs while the condition holds the lock object. The condition does not
        /// act on its own: the owner decides what to do in the callback.
        /// </remarks>
        internal sealed class TimedCondition
        {
            private readonly TimeSpan _timeout;
            private readonly object _lock;
            private readonly Action _onMet;
            private CancellationTokenSource _canceller;

            public TimedCondition(TimeSpan timeout, object lockObject, Action onMet)
            {
                _timeout = timeout;
                _lock = lockObject ?? throw new ArgumentNullException(nameof(lockObject));
                _onMet = onMet ?? throw new ArgumentNullException(nameof(onMet));
            }

            /// <summary>
            /// Starts the timeout. Does nothing if the condition is already armed.
            /// </summary>
            public void Arm() => Arm(_timeout);

            /// <summary>
            /// Starts a timeout of the given length, in place of the condition's own. Does nothing if the
            /// condition is already armed.
            /// </summary>
            public void Arm(TimeSpan timeout)
            {
                if (_canceller != null)
                {
                    return;
                }

                var canceller = new CancellationTokenSource();
                _canceller = canceller;
                var cancellationToken = canceller.Token;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(timeout, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    lock (_lock)
                    {
                        // The owner can disarm the condition, or disarm and arm it again, after the delay ends.
                        if (_canceller != canceller)
                        {
                            return;
                        }

                        _canceller = null;
                        canceller.Dispose();
                        _onMet();
                    }
                }, cancellationToken);
            }

            /// <summary>
            /// Stops the timeout. Does nothing if the condition is not armed.
            /// </summary>
            public void Disarm()
            {
                if (_canceller == null)
                {
                    return;
                }

                _canceller.Cancel();
                _canceller.Dispose();
                _canceller = null;
            }
        }
    }
}
