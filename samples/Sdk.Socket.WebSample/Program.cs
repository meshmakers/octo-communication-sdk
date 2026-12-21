using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.Common.Web.Sockets;
using Sdk.Socket.WebSample;

var plugBuilder = new WebAdapterBuilder();

await plugBuilder.RunAsync(args, builder =>
    {
        builder.Services.AddSingleton<IAdapterService, WebDemoAdapterService>();

        // FromHttpRequest@2 with the edge defaults: every route needs Adapter:HttpTrigger:SiteToken in the header
        // X-Octo-Site-Token; browser pages of Adapter:HttpTrigger:AllowedOrigins may call the routes.
        builder.Services.AddDataPipeline().AddHttpRequestTrigger();

        // Add services to the container.
        builder.Services.AddControllers();
        // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
        builder.Services.AddOpenApi();
    },
    app =>
    {
        // Configure the HTTP request pipeline.
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }
        
        
        app.UseHttpsRedirection();

        app.UseAuthorization();

        app.UseHttpRequestTriggers();

        app.MapControllers();
        
    });




