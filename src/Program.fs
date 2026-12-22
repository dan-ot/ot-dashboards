namespace DashboardFunctions

open Microsoft.Extensions.Hosting

module Program =
    [<EntryPoint>]
    let main _ =
        let host =
            HostBuilder()
                .ConfigureFunctionsWorkerDefaults()
                .Build()
        host.Run()
        0
