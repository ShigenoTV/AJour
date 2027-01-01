namespace AJour.App;

/// <summary>Un point du bilan de santé, tel qu'affiché.</summary>
public sealed record HealthRow(HealthCheck Check)
{
    public bool HasLink => Check.Link is not null;

    /// <summary>Icône de la police Segoe Fluent Icons. L'état est aussi écrit en toutes lettres.</summary>
    public string Icon => Check.State switch
    {
        HealthState.Ok => "\uE73E",
        HealthState.Problem => "\uE783",
        HealthState.Warning => "\uE7BA",
        HealthState.Unknown => "\uE9CE",
        _ => "\uE946",
    };

    public string Status => Check.State switch
    {
        HealthState.Ok => "Bon",
        HealthState.Problem => "Problème",
        HealthState.Warning => "À surveiller",
        HealthState.Unknown => "Non vérifié",
        _ => "À savoir",
    };

    public string Tone => Check.State.ToString();
}
