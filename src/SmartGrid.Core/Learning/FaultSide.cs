namespace SmartGrid.Core.Learning;

public enum FaultSide { Unsure, Network, Customer }

/// <summary>What is known when one customer without supply calls and the station has voltage.</summary>
/// <param name="MeterDark">Whether the meter of the customer says that it has no supply; null when it has said nothing lately.</param>
/// <param name="Neighbours">Other customers of the same place who called in the last hours.</param>
/// <param name="DarkMeters">Other meters of the same place without supply.</param>
/// <param name="Alike">Earlier calls of this kind for which it is written down what it was.</param>
/// <param name="AtCustomer">So many of them were in the home.</param>
public sealed record SideFacts(bool? MeterDark, int Neighbours, int DarkMeters, int Alike, int AtCustomer)
{
    public const int LeastAlike = 5, LeastDark = 2;
    private const double Mostly = 0.7;

    /// <summary>Present signs come before the past.</summary>
    public FaultSide Side => MeterDark == true || Neighbours > 0 || DarkMeters >= LeastDark ? FaultSide.Network
        : MeterDark == false ? FaultSide.Customer
        : Alike < LeastAlike ? FaultSide.Unsure
        : AtCustomer >= Mostly * Alike ? FaultSide.Customer
        : AtCustomer <= (1 - Mostly) * Alike ? FaultSide.Network : FaultSide.Unsure;
}

/// <summary>Reads from the words of a closed call or order whether the fault was in the home. In Serbian and English, by a list of words.</summary>
public static class FaultSides
{
    private static readonly string[] Home = ["kod potrosaca", "instalacij", "u kuci", "kucn", "zastitna sklopk", "fid sklopk", "unutrasn", "u stanu", "customer side", "at the customer", "in the house", "in the home", "house wiring", "internal wiring", "residual current"],
        Network = ["spojnic", "kabl", "provodnik", " stubu", " stuba", "u stanici", "u trafostanici", " izvod ", " izvodu", " izvoda", "prikljucak", "cable", "conductor", " pole", "joint", "in the substation", "feeder", "service line"],
        Not = ["nije ", "nema kvara", " not ", "isn't"];

    public static FaultSide Of(string text)
    {
        var plain = " " + LanguageTasks.Plain(text) + " ";
        if (Not.Any(plain.Contains)) return FaultSide.Unsure;
        var (home, network) = (Home.Any(plain.Contains), Network.Any(plain.Contains));
        return home == network ? FaultSide.Unsure : home ? FaultSide.Customer : FaultSide.Network;
    }
}
