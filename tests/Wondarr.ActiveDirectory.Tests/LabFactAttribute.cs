using Xunit;

namespace Wondarr.ActiveDirectory.Tests;

/// <summary>
/// A fact that needs the throwaway domain <c>scripts/ad-lab.sh</c> makes. Elsewhere it is reported as skipped.
/// </summary>
public sealed class LabFactAttribute : FactAttribute
{
    /// <summary>Initialises a new instance of the <see cref="LabFactAttribute"/> class.</summary>
    public LabFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WONDARR_AD_LAB")))
        {
            Skip = "Needs a domain: scripts/ad-lab.sh makes one and runs these.";
        }
    }
}
