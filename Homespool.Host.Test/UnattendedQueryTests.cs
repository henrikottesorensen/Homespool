using System;
using System.Linq;
using System.Runtime.CompilerServices;

using AwesomeAssertions;

using Homespool.Host.PrusaConnect.Commands;
using Homespool.Model;

namespace Homespool.Host.Test;

/// <summary>
/// What may be asked of a printer with nobody's permission behind it.
/// </summary>
public sealed class UnattendedQueryTests
{
    /// <summary>
    /// <b>Every unattended question requires no more than <see cref="Capability.ViewPrinter"/></b> -
    /// the floor that says it changes nothing. A command that acts, marked by mistake, would be sent on
    /// nobody's authority.
    /// </summary>
    [Fact]
    public void EveryUnattendedQueryOnlyViewsThePrinter()
    {
        Type[] queries = [.. typeof(IUnattendedQuery<>).Assembly
                                                        .GetTypes()
                                                        .Where(type => type.IsClass && !type.IsAbstract && type.GetInterfaces().Any(IsUnattendedQuery))];

        queries.Should().NotBeEmpty("the plate's two questions are unattended");

        foreach (Type query in queries)
        {
            ISendableCommand command = (ISendableCommand)RuntimeHelpers.GetUninitializedObject(query);

            command.RequiredCapability.Should().Be(Capability.ViewPrinter, $"{query.Name} is asked on nobody's authority");
        }
    }

    private static bool IsUnattendedQuery(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IUnattendedQuery<>);
    }
}
