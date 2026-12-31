# Telemetry

vPole can send the logs, metrics and traces of your services to a monitoring system that accepts OpenTelemetry data.

## When to use it

Use it to search older logs, to draw charts or to get alerts. vPole does not store this data and does not show it: you
read it in your monitoring system. The **Logs** section of a web service works without it.

## What it needs

- A monitoring system with an OTLP address that your installation can reach, and usually a key or a token for it.
- The [role](../../tenants/guide/organization.md#roles) Member or higher in the group of the destination, and in the
  group of every service or default that uses it.
- The telemetry collector in your installation. A platform administrator sets it up.

## Add a destination

A destination is the address of your monitoring system and the way to sign in there.

1. On the **Telemetry** page, choose **New destination**.
2. Enter a name, select the group and enter the **OTLP endpoint**. Choose the protocol that your monitoring system names.
3. Under **Headers**, add the header that carries the key, for example `Authorization`. Its value comes from a secret of the
   same group. vPole reads the secret, and your services never see it.
4. Choose **Create destination**.

Nothing is sent until a group or a service uses the destination.

## Choose what sends data

For a whole group, open the **Configuration** section of the group and choose **Choose a default** or **Change default** under
**Telemetry**. Every service without a
choice of its own follows it, also a service that you create later.

For one service, choose **Change** or **Choose a destination** under **Telemetry** in its **Overview** section:

- **Default of the group** follows the group, also when its default changes later.
- **Own destination** is only for this service.
- **Nowhere** sends nothing, whatever the group uses.

A change restarts nothing. It can take a few minutes until the data arrives at the new place.

A new service in a group with a default sends to it from its first line. When you have just chosen the default, wait one or
two minutes before you create the service: vPole has to apply the default first.

A new service also sends to the default of its group when you choose **Own destination** or **Nowhere** for it, until vPole
has applied your choice. This usually takes one or two minutes. If the group has no default, the first data of a new service with its own destination is lost.

## What is sent

- **Logs**: what the containers write to their output.
- **Metrics**: CPU and memory of every service. PostgreSQL, Redis and SeaweedFS add metrics of their own.
- **Traces**: only what your application sends itself. PostgreSQL, Redis and SeaweedFS send no traces.

If your application has metrics in the Prometheus format, enter **Metrics port** and **Metrics path** in the
**Configuration** section of the web service. Use a port of its own: everyone on the internet can read metrics on the port
of a public service.

## Send data from your application

An application with an OpenTelemetry SDK can send its own logs, metrics and traces. vPole sets the address, the protocol
and the name of the service in the variables that these SDKs read, such as `OTEL_EXPORTER_OTLP_ENDPOINT`. Usually
you only have to turn on the OTLP exporter in the application.

### The header of vPole

vPole accepts this data only with the header `x-vpole-deployment`, which tells it which deployment sends. The variable
`OTEL_EXPORTER_OTLP_HEADERS` already has it. An application that sets OTLP headers in its code replaces the variable, so it
has to send this header too.

If the service has its own `OTEL_EXPORTER_OTLP_ENDPOINT`, vPole does not set `OTEL_EXPORTER_OTLP_HEADERS`. With the address
of another collector this is right: your data goes there, and the header is not needed. With the address of the
collector of vPole the header is missing. Then do one of these:

- Remove your variable. vPole sets the address and the header.
- Keep it and add the header yourself. Its value is the ID after `vpole.resource_deployment.id=` in
  `OTEL_RESOURCE_ATTRIBUTES`. vPole sets this variable unless the service has its own.

Without the header the data is dropped, and the application gets no error. The **Overview** section of the service then says
**vPole drops data of this application**.

## When data does not arrive

The page of the destination and the **Overview** section of the service say whether the data arrives, and why not.

- **Delivering**: the destination accepted the last data. The state stays when a service has nothing new to send.
- **No data yet**: nothing was sent since the destination was chosen or changed.
- **Failing**: the reason stands beside it, for example that the destination rejects the credentials.

vPole keeps data for up to one hour while a destination does not answer, as long as there is room. After that, data is
lost.

The state of the telemetry does not change the status of the service.

## Limits

- The name, the group and the isolation scope of a destination cannot be changed later.
- A destination that a service or a group uses cannot be deleted. Its page shows where it is used,
  and says when some of these places are in groups that you cannot see.
- The page of a function does not show its telemetry. It follows the default of its group.
- The default of a group cannot be declared in Git.
- Git cannot declare the telemetry of a service that has a choice made in the console. Set it back to
  **Default of the group** first.

---

Next: [Resource groups](../../resource-groups/guide/resource-groups.md).
