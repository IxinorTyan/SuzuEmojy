using System;
using System.Threading;

namespace SuzuEmojy.Windows;

// UI-owned replaceable reads. A superseded or departed request cannot publish,
// and the reader retains its token source until its own asynchronous work ends.
internal sealed class LatestRequestScope
{
    private Request? current;
    internal Request Begin()
    {
        Cancel();
        return current = new(this);
    }
    internal void Cancel()
    {
        var previous = current;
        current = null;
        previous?.Cancel();
    }
    internal sealed class Request(LatestRequestScope owner) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        internal CancellationToken Token => cancellation.Token;
        internal bool AcceptsResult => owner.current == this && !Token.IsCancellationRequested;
        internal void Cancel() => cancellation.Cancel();
        public void Dispose()
        {
            if (owner.current == this) owner.current = null;
            cancellation.Dispose();
        }
    }
}
