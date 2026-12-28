global using System;
using Coflnet.Core;
using Coflnet.Security.OpenBao;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using System.Threading.Tasks;
using Sky.PlayerInfo.Infrastructure;
using Sky.PlayerInfo.Service;
using ISession = Cassandra.ISession;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;

namespace Sky.PlayerInfo
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            Console.WriteLine("uuid: " + new Guid("9b5f43a35815412f837f99944af4faf8"));
            if (args.Contains("move-history"))
            {
                // otherwise cut off inventories can pass as complete ones
                AppContext.SetSwitch("System.IO.Compression.UseStrictValidation", true);
                // the job's options are not configuration values
                using var job = CreateHostBuilder(args.TakeWhile(a => a != "move-history").ToArray()).Build();
                Environment.ExitCode = await ProfileHistory.Run(job.Services.GetRequiredService<ISession>(), args);
                return;
            }
            using var host = CreateHostBuilder(args).Build();
            await DatabaseReadiness.CheckAsync(host.Services);
            await host.RunAsync();
        }

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureAppConfiguration((_, config) => config.AddOpenBaoFromEnvironment())
                .ConfigureLogging((context, logging) =>
                {
                    // Shared OTel logging configuration from Coflnet.Core.
                    // Bridges ILogger -> OTLP (HttpProtobuf) with trace-log correlation,
                    // k8s pod attributes, and DEV_LOGGING console fallback.
                    logging.AddOpenTelemetryLogging(
                        context.Configuration,
                        context.Configuration["JAEGER_SERVICE_NAME"] ?? "sky-player-profile");
                })
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                });
    }
}
