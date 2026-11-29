using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

if (RuntimeInformation.FrameworkDescription != ".NET 10.0.15")
    throw new InvalidOperationException("Require exact Linux x64 runtime.");
if (args is ["issue", var issueCount, var rateText, var issueRaw, var issueInfo])
{
    var report = PipePacing.Issue(int.Parse(issueCount), int.Parse(rateText), issueRaw);
    using var f = File.Open(issueInfo,FileMode.CreateNew,FileAccess.Write);
    JsonSerializer.Serialize(f, report);
}
else if (args is ["sink",var sinkCount, var pause, var ready, var sinkRaw, var sinkInfo])
{
    static ValueTask<int> Consume(int slot,int id,CancellationToken ct) => new(slot+id);
    var report=await PipePacing.Consume(int.Parse(sinkCount),pause=="yes",ready,sinkRaw,Consume,
        () => Task.CompletedTask,CancellationToken.None);
    using var f=File.Open(sinkInfo,FileMode.CreateNew,FileAccess.Write);
    JsonSerializer.Serialize(f,report);
}
else throw new ArgumentException("issue COUNT RATE RAW INFO | sink COUNT PAUSE READY RAW INFO");
