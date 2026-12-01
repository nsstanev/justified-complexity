using OutboundCall;
using Polly;

// "dotnet run -- demo" runs the demo client against a shop and a courier that are already running.
if (args is ["demo", ..])
{
    return await Demo.RunAsync(
        args.Length > 1 ? args[1] : "http://localhost:5095",
        args.Length > 2 ? args[2] : "http://localhost:5096");
}

var builder = WebApplication.CreateBuilder(args);
var role = builder.Configuration["Role"] ?? "shop";

if (role == "courier")
{
    builder.Services.AddSingleton<CourierState>();
}
else
{
    var courier = new Uri(builder.Configuration["Courier:BaseUrl"]!);

    // 1. Defaults: the call may take 100 seconds.
    builder.Services.AddHttpClient<BareCourier>(c => c.BaseAddress = courier);

    // 2. A timeout. The retry loop is in RetryingCourier.
    builder.Services.AddHttpClient<RetryingCourier>(c =>
    {
        c.BaseAddress = courier;
        c.Timeout = TimeSpan.FromMilliseconds(500);
    });

    // 3. After the checklist.
    builder.Services.AddHttpClient<CheckedCourier>(c => c.BaseAddress = courier)
        .AddStandardResilienceHandler(o =>
        {
            o.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(500);  // one try
            o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(2);    // all tries together, waits included

            o.Retry.MaxRetryAttempts = 2;
            o.Retry.Delay = TimeSpan.FromMilliseconds(100);
            o.Retry.BackoffType = DelayBackoffType.Exponential;
            o.Retry.UseJitter = true;

            // When 8 of 10 calls within 4 seconds have failed, stop calling for a second, then try one.
            o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(4);
            o.CircuitBreaker.MinimumThroughput = 10;
            o.CircuitBreaker.FailureRatio = 0.8;
            o.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(1);
        });
}

var app = builder.Build();

if (role == "courier")
{
    app.MapCourier();
}
else
{
    app.MapShop();
}

app.MapGet("/health", () => Results.Ok(role));

app.Run();
return 0;
