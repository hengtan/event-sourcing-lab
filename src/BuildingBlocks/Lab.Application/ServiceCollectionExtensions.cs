using Microsoft.Extensions.DependencyInjection;

namespace Lab.Application;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers a handler and wraps it with idempotency when the command asks for it.</summary>
    public static IServiceCollection AddCommandHandler<TCommand, TResult, THandler>(this IServiceCollection services)
        where TCommand : ICommand<TResult>
        where THandler : class, ICommandHandler<TCommand, TResult>
    {
        services.AddScoped<THandler>();

        if (typeof(IIdempotentCommand).IsAssignableFrom(typeof(TCommand)))
        {
            var decorator = typeof(IdempotentCommandHandler<,>).MakeGenericType(typeof(TCommand), typeof(TResult));
            services.AddScoped<ICommandHandler<TCommand, TResult>>(sp =>
                (ICommandHandler<TCommand, TResult>)ActivatorUtilities.CreateInstance(
                    sp, decorator, sp.GetRequiredService<THandler>()));
        }
        else
        {
            services.AddScoped<ICommandHandler<TCommand, TResult>>(sp => sp.GetRequiredService<THandler>());
        }

        return services;
    }
}
