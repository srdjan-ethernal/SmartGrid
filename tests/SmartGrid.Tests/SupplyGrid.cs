using SmartGrid.Core;

namespace SmartGrid.Tests;

internal static class SupplyGrid
{
    private static readonly CableType Cable = new("test", 0.2, 0.1, 300);

    /// <summary>
    /// TS 35/10 Centar with two transformers on separate 10 kV sections and an open coupler, and TS 35/10 Sever.
    /// The 35 kV lines form a ring: S–C2–Sever–S.
    /// </summary>
    public static GridModel Centar()
    {
        var supply = new SupplyBuilder()
            .Bus("V", "TS 110/35 Grad", 110).Bus("S", "TS 110/35 Grad", 35)
            .Bus("C1", "TS 35/10 Centar", 35).Bus("C2", "TS 35/10 Centar", 35).Bus("N", "TS 35/10 Sever", 35)
            .Infeed("Prenos", "V", 3000)
            .Transformer("T110", "V", "S", 40, 11, targetPu: 1.04)
            .Line("L1", "S", "C1", 1.2, 2.4, 400).Line("L2", "S", "C2", 1.2, 2.4, 400)
            .Line("L3", "S", "N", 2, 4, 400).Line("L4", "C2", "N", 1, 2, 400)
            .Coupler("SP35", "C1", "C2", closed: false)
            .Substation("T1", 0, "C1").Substation("T2", 1, "C2").Substation("T3", 2, "N")
            .Build();
        return new GridBuilder(10, "Centar")
            .Source("A", "Centar T1", 0, 0, 8, 6).Source("B", "Centar T2", 0, 100, 8, 6).Source("D", "Sever", 0, 300, 8, 6)
            .Station("A1", "A1", 100, 0, 900, 300, LoadProfile.Residential).Station("A2", "A2", 200, 0, 900, 300, LoadProfile.Residential)
            .Station("B1", "B1", 100, 100, 900, 300, LoadProfile.Residential).Station("D1", "D1", 100, 300, 900, 300, LoadProfile.Residential)
            .Feeder("FA", "A", "A1", 1, Cable).Section("A1", "A2", 1, Cable)
            .Feeder("FB", "B", "B1", 1, Cable).Feeder("FD", "D", "D1", 1, Cable)
            .Coupler("A", "B")
            .Supply(supply)
            .Build();
    }
}
