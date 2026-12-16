namespace Pole.AppHost.MongoDb;

internal sealed record PoleMongoResources(
    IResourceBuilder<MongoDBServerResource> Server,
    IResourceBuilder<MongoReplicaSetResource> ReplicaSet
);

internal static class PoleMongoResourceExtensions
{
    public static PoleMongoResources AddPoleMongoResources(this IDistributedApplicationBuilder builder, bool e2eEnabled)
    {
        var mongoEntrypointPath = Path.Combine(builder.AppHostDirectory, "MongoDb", "mongo-entrypoint.sh");
        var mongoEntrypointScript = File.ReadAllText(mongoEntrypointPath);

        var mongoUsername = builder.AddParameter("mongo-username");
        var mongoPassword = builder.AddParameter("mongo-password", secret: true);
#pragma warning disable ASPIRECERTIFICATES001 // Aspire's documented local TLS opt-out is experimental.
        var mongoServer = builder.AddMongoDB("pole-mongo", userName: mongoUsername, password: mongoPassword)
            .WithImageTag("7.0")
            // The local replica-set bootstrap and Mongo Express use plaintext connections.
            .WithoutHttpsCertificate()
            // Avoid executing a host bind mount, which rootless SELinux runtimes can deny.
            .WithEntrypoint("/bin/bash")
            .WithArgs("-c", mongoEntrypointScript, "mongo-entrypoint")
            .WithMongoExpress(options =>
            {
                if (!e2eEnabled)
                    options.WithLifetime(ContainerLifetime.Persistent);
            })
            .WithReplicaSet();
#pragma warning restore ASPIRECERTIFICATES001
        if (!e2eEnabled)
            mongoServer.WithEndpoint(
                    "tcp",
                    endpoint =>
                    {
                        endpoint.Port = 27017;
                        endpoint.TargetPort = 27017;
                        endpoint.IsProxied = false;
                    },
                    createIfNotExists: true)
                .WithDataVolume("pole-mongo-data")
                .WithLifetime(ContainerLifetime.Persistent);
        else
            mongoServer.WithLifetime(ContainerLifetime.Session);

        return new PoleMongoResources(mongoServer, builder.AddMongoReplicaSet("pole-database", mongoServer.Resource));
    }
}
