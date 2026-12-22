using System;
using VoyageForge.Rpc.Samples.Echo;

Console.WriteLine(await EchoDemo.RunAsync(args.Length == 0 ? 9000 : int.Parse(args[0])));
