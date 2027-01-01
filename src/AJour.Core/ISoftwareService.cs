namespace AJour;

/// <summary>Mise à jour des logiciels. Permet aussi de brancher un service factice.</summary>
public interface ISoftwareService
{
    Task<IReadOnlyList<SoftwareUpdate>> CheckAsync();

    /// <param name="acceptAgreements">À n'activer que si l'utilisateur a accepté les contrats affichés.</param>
    Task<InstallOutcome> InstallAsync(
        IReadOnlyCollection<string> ids, bool acceptAgreements, bool restorePoint, Action<InstallProgress>? progress);

    /// <summary>Installe un logiciel du catalogue winget qui n'est pas encore sur le PC.</summary>
    Task<InstallResult> InstallNewAsync(string id, Action<string>? progress);
}
