using System;
using System.Threading;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
foreach (var line in await BidirectionalSessionSample.RunAsync(timeout.Token))
    Console.WriteLine(line);
