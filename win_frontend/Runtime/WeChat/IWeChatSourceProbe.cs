using System;
using System.Threading;

namespace SuzuEmojy.Windows.WeChat;

internal interface IWeChatSourceProbe : IDisposable
{
    bool IsRunning { get; }
    int ManagerCount { get; }
    long BytesRead { get; }
    void Locate(CancellationToken token);
    QtSourceProbe.DragSnapshot? Capture();
}
