// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Mediator;
using Pole.Platform.Hosting;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class MediatorOutcomeHandlerTests
{
    [Fact]
    public void MediatorResultCarriesTheRequestOutcome()
    {
        MediatorResult<string> result = "created";

        var outcome = result switch
        {
            string value => value,
            PipelineRejected => throw new XunitException("Expected a request outcome."),
        };

        Assert.Equal("created", outcome);
    }

    [Fact]
    public void MediatorResultAcceptsAPluginDefinedRejection()
    {
        MediatorResult<string> result = new PipelineRejected(new PluginPolicyRejected("plugin.policy.denied"));

        var reason = result switch
        {
            string => throw new XunitException("Expected a pipeline rejection."),
            PipelineRejected rejected => rejected.Reason,
        };

        var rejection = Assert.IsType<PluginPolicyRejected>(reason);
        Assert.Equal("plugin.policy.denied", rejection.Code);
    }

    [Fact]
    public void PipelineRejectionRequiresATypedReason()
    {
        Assert.Throws<ArgumentNullException>(() => new PipelineRejected(null!));
    }

    [Fact]
    public void RequestValidationRejectionRequiresFieldErrors()
    {
        Assert.Throws<ArgumentNullException>(() => new RequestValidationRejected(null!));
        Assert.Throws<ArgumentException>(() => new RequestValidationRejected(new Dictionary<string, string[]>()));
        Assert.Throws<ArgumentException>(() => new RequestValidationRejected(
            new Dictionary<string, string[]>
            {
                ["Body.Name"] = [],
            }));
    }

    [Fact]
    public void RequestValidationRejectionOwnsAnImmutableSnapshot()
    {
        var messages = new[] { "Name is required." };
        var errors = new Dictionary<string, string[]>
        {
            ["Body.Name"] = messages,
        };

        var rejection = new RequestValidationRejected(errors);
        messages[0] = "Changed.";
        errors["Body.Name"] = ["Replaced."];

        Assert.Equal("Name is required.", Assert.Single(rejection.Errors["Body.Name"]));
        Assert.IsAssignableFrom<IReadOnlyList<string>>(rejection.Errors["Body.Name"]);
    }

    [Fact]
    public async Task RegistrationScanner_DiscoversOutcomeHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPoleMediator(typeof(MediatorOutcomeHandlerTests).Assembly);
        await using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IMediatorOutcomeHandler<OutcomeRequest, string>>();

        Assert.IsType<OutcomeHandler>(handler);
    }

    [Fact]
    public async Task OutcomeHandler_ReturnsOutcomeThroughMediatorPipeline()
    {
        var handler = new OutcomeHandler();
        await using var provider = CreateProvider(handler);
        var mediator = provider.GetRequiredService<IMediator>();

        var result = await mediator.Send(new OutcomeRequest("created"));

        var outcome = result switch
        {
            string value => value,
            PipelineRejected => throw new XunitException("Expected a request outcome."),
        };

        Assert.Equal("created", outcome);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PluginBehavior_CanRejectBeforeOutcomeHandler()
    {
        var handler = new OutcomeHandler();
        await using var provider = CreateProvider(handler, shortCircuit: true);
        var mediator = provider.GetRequiredService<IMediator>();

        var result = await mediator.Send(new OutcomeRequest("not-reached"));

        var reason = result switch
        {
            string => throw new XunitException("Expected a pipeline rejection."),
            PipelineRejected rejected => rejected.Reason,
        };

        var rejection = Assert.IsType<PluginPolicyRejected>(reason);
        Assert.Equal("plugin.policy.denied", rejection.Code);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PipelineBehaviors_PreserveRegistrationOrder()
    {
        var trace = new List<string>();
        var handler = new OutcomeHandler(trace);
        var services = new ServiceCollection();
        services.AddSingleton<IMediator, Mediator.Mediator>();
        services.AddSingleton<IMediatorOutcomeHandler<OutcomeRequest, string>>(handler);
        services.AddSingleton<IPipelineBehavior<OutcomeRequest, string>>(new RecordingBehavior("outer", trace));
        services.AddSingleton<IPipelineBehavior<OutcomeRequest, string>>(new RecordingBehavior("inner", trace));
        await using var provider = services.BuildServiceProvider();
        var mediator = provider.GetRequiredService<IMediator>();

        var result = await mediator.Send(new OutcomeRequest("created"));

        var outcome = result.Match(value => value, _ => throw new XunitException("Expected a request outcome."));
        Assert.Equal("created", outcome);
        Assert.Equal(["outer:before", "inner:before", "handler", "inner:after", "outer:after"], trace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerException_ReachesTheCallerUnchanged(bool afterReturningTask)
    {
        var expected = new TimeoutException("handler failed");
        Func<Task<string>> handle = afterReturningTask
            ? async () =>
            {
                await Task.Yield();
                throw expected;
            }
            : () => throw expected;
        await using var provider = CreateProbeProvider(handle);
        var mediator = provider.GetRequiredService<IMediator>();

        var actual = await Assert.ThrowsAsync<TimeoutException>(() => mediator.Send(new ProbeRequest()));

        Assert.Same(expected, actual);
    }

    [Theory]
    [InlineData(typeof(InternalBehavior))]
    [InlineData(typeof(ExplicitBehavior))]
    public async Task PipelineBehavior_RunsWithoutAPublicHandleMethod(Type behaviorType)
    {
        var trace = new List<string>();
        await using var provider = CreateProbeProvider(
            () =>
            {
                trace.Add("handler");
                return Task.FromResult("created");
            },
            services => services
                .AddSingleton<ICollection<string>>(trace)
                .AddSingleton(typeof(IPipelineBehavior<ProbeRequest, string>), behaviorType));
        var mediator = provider.GetRequiredService<IMediator>();

        var result = await mediator.Send(new ProbeRequest());

        var outcome = result.Match(value => value, _ => throw new XunitException("Expected a request outcome."));
        Assert.Equal("created", outcome);
        Assert.Equal(["behavior", "handler"], trace);
    }

    [Fact]
    public async Task MissingHandler_FailsWithTheRequestType()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<IMediator, Mediator.Mediator>()
            .BuildServiceProvider();
        var mediator = provider.GetRequiredService<IMediator>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.Send(new ProbeRequest()));

        Assert.Contains(typeof(ProbeRequest).FullName!, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachScope_UsesItsOwnHandlerAndBehavior()
    {
        await using var provider = new ServiceCollection()
            .AddScoped<IMediator, Mediator.Mediator>()
            .AddScoped<ScopeCalls>()
            .AddScoped<IMediatorOutcomeHandler<ScopedRequest, string>, ScopedHandler>()
            .AddScoped<IPipelineBehavior<ScopedRequest, string>, ScopedBehavior>()
            .BuildServiceProvider();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        await first.ServiceProvider.GetRequiredService<IMediator>().Send(new ScopedRequest());
        await second.ServiceProvider.GetRequiredService<IMediator>().Send(new ScopedRequest());

        AssertOwnInstances(first.ServiceProvider);
        AssertOwnInstances(second.ServiceProvider);

        static void AssertOwnInstances(IServiceProvider scope) => Assert.Collection(
            scope.GetRequiredService<ScopeCalls>().Instances,
            behavior => Assert.Same(scope.GetRequiredService<IPipelineBehavior<ScopedRequest, string>>(), behavior),
            handler => Assert.Same(
                scope.GetRequiredService<IMediatorOutcomeHandler<ScopedRequest, string>>(),
                handler));
    }

    private static ServiceProvider CreateProbeProvider(
        Func<Task<string>> handle,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMediator, Mediator.Mediator>();
        services.AddSingleton<IMediatorOutcomeHandler<ProbeRequest, string>>(new ProbeHandler(handle));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreateProvider(OutcomeHandler handler, bool shortCircuit = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMediator, Mediator.Mediator>();
        services.AddSingleton<IMediatorOutcomeHandler<OutcomeRequest, string>>(handler);
        services.AddSingleton<IPipelineBehavior<OutcomeRequest, string>>(new ShortCircuitBehavior(shortCircuit));
        return services.BuildServiceProvider();
    }

    public sealed record OutcomeRequest(
        string Outcome
    ) : IMediatorRequest<string>;

    private sealed record PluginPolicyRejected(
        string Code
    ) : IMediatorRejection;

    public sealed class OutcomeHandler(
        ICollection<string>? trace = null
    ) : IMediatorOutcomeHandler<OutcomeRequest, string>
    {
        public int Calls { get; private set; }

        public Task<string> HandleAsync(OutcomeRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            trace?.Add("handler");
            return Task.FromResult(request.Outcome);
        }
    }

    public sealed class ShortCircuitBehavior(
        bool shortCircuit
    ) : IPipelineBehavior<OutcomeRequest, string>
    {
        public Task<MediatorResult<string>> Handle(
            OutcomeRequest request,
            RequestHandlerDelegate<string> next,
            CancellationToken cancellationToken) => shortCircuit
            ? Task.FromResult<MediatorResult<string>>(
                new PipelineRejected(new PluginPolicyRejected("plugin.policy.denied")))
            : next();
    }

    public sealed class RecordingBehavior(
        string name,
        ICollection<string> trace
    ) : IPipelineBehavior<OutcomeRequest, string>
    {
        public async Task<MediatorResult<string>> Handle(
            OutcomeRequest request,
            RequestHandlerDelegate<string> next,
            CancellationToken cancellationToken)
        {
            trace.Add($"{name}:before");
            var result = await next();
            trace.Add($"{name}:after");
            return result;
        }
    }

    public sealed record ProbeRequest : IMediatorRequest<string>;

    public sealed class ProbeHandler(
        Func<Task<string>> handle
    ) : IMediatorOutcomeHandler<ProbeRequest, string>
    {
        public Task<string> HandleAsync(ProbeRequest request, CancellationToken cancellationToken = default) => handle();
    }

    internal sealed class InternalBehavior(
        ICollection<string> trace
    ) : IPipelineBehavior<ProbeRequest, string>
    {
        public Task<MediatorResult<string>> Handle(
            ProbeRequest request,
            RequestHandlerDelegate<string> next,
            CancellationToken cancellationToken)
        {
            trace.Add("behavior");
            return next();
        }
    }

    public sealed class ExplicitBehavior(
        ICollection<string> trace
    ) : IPipelineBehavior<ProbeRequest, string>
    {
        Task<MediatorResult<string>> IPipelineBehavior<ProbeRequest, string>.Handle(
            ProbeRequest request,
            RequestHandlerDelegate<string> next,
            CancellationToken cancellationToken)
        {
            trace.Add("behavior");
            return next();
        }
    }

    public sealed record ScopedRequest : IMediatorRequest<string>;

    public sealed class ScopeCalls
    {
        public List<object> Instances { get; } = [];
    }

    public sealed class ScopedHandler(
        ScopeCalls calls
    ) : IMediatorOutcomeHandler<ScopedRequest, string>
    {
        public Task<string> HandleAsync(ScopedRequest request, CancellationToken cancellationToken = default)
        {
            calls.Instances.Add(this);
            return Task.FromResult("created");
        }
    }

    public sealed class ScopedBehavior(
        ScopeCalls calls
    ) : IPipelineBehavior<ScopedRequest, string>
    {
        public Task<MediatorResult<string>> Handle(
            ScopedRequest request,
            RequestHandlerDelegate<string> next,
            CancellationToken cancellationToken)
        {
            calls.Instances.Add(this);
            return next();
        }
    }
}
