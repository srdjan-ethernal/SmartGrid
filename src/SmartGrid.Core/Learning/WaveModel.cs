namespace SmartGrid.Core.Learning;

/// <summary>What the shape of the current says has happened. The order is that of the last layer of the network: only add at the end.</summary>
public enum WaveKind { ShortCircuit, Arc, SelfClearing, TreeContact, Lightning, Inrush, MotorStart, BrokenConductor, CapacitorSwitching, LoadChange }

/// <param name="Shares">By <see cref="WaveKind"/>, how sure the model is.</param>
public sealed record WaveAnswer(WaveKind Kind, double Confidence, IReadOnlyList<double> Shares);

/// <summary>Currents and voltages of the three phases, evenly sampled.</summary>
/// <param name="V">Null when the recording has no voltages.</param>
public sealed record Wave(double[] Ia, double[] Ib, double[] Ic, double[][]? V, double SamplesPerCycle);

/// <summary>
/// Recognises from the shape of the current what has happened: a real short circuit, the first signs of a cable that is about to fail,
/// the energising of a transformer… The network looks at twelve cycles around the event. It was trained on waveforms calculated by
/// <see cref="WaveSimulator"/> and learns further from what people confirm.
/// </summary>
public static class WaveModel
{
    public const int PerCycle = 32, Cycles = 12, Channels = 7, Steps = PerCycle * Cycles;
    public const string Name = "wave";
    public static readonly IReadOnlyList<LayerShape> Shape =
        [new("conv", Channels, 20, 9, 2), new("conv", 20, 28, 7, 2), new("conv", 28, 36, 5, 2), new("conv", 36, 40, 5, 2), new("pool", 40, 80), new("dense", 80, 32), new("dense", 32, 10)];

    /// <summary>What the network sees, or null when the recording is too short or empty.</summary>
    public static float[]? Input(Wave wave)
    {
        var source = wave.Ia.Length;
        if (wave.SamplesPerCycle < 8 || source < 3 * wave.SamplesPerCycle) return null;
        var length = (int)(source / wave.SamplesPerCycle * PerCycle);
        var i = new[] { wave.Ia, wave.Ib, wave.Ic }.Select(x => Resample(x, length)).ToArray();
        var v = wave.V?.Select(x => Resample(x, length)).ToArray();
        // Where the current first differs clearly from the cycle before.
        var change = new double[length];
        for (var t = PerCycle; t < length; t++) change[t] = i.Max(p => Math.Abs(p[t] - p[t - PerCycle]));
        var most = change.Max();
        var begins = most > 0 ? Array.FindIndex(change, d => d >= 0.25 * most) : length / 3;
        var from = Math.Clamp(begins - 3 * PerCycle, 0, Math.Max(0, length - Steps));
        // One size for a small and a large feeder: the current before the event is one, and the size of the rest is compressed.
        double Rms(double[] x, int start) { double sum = 0; for (var t = start; t < start + PerCycle; t++) sum += x[t] * x[t]; return Math.Sqrt(sum / PerCycle); }
        var before = Math.Max(i.Max(p => Rms(p, from)), 1e-3 * i.Max(p => p.Max(Math.Abs)));
        if (before <= 0) return null;
        var volt = v?.Max(p => Rms(p, from)) ?? 0;
        var input = new float[Steps * Channels];
        for (var t = 0; t < Steps; t++)
        {
            var at = Math.Min(from + t, length - 1);
            if (from + t >= length) break; // what is missing at the end stays empty
            var sum = 0.0;
            for (var p = 0; p < 3; p++)
            {
                sum += i[p][at];
                input[t * Channels + p] = Squeeze(i[p][at] / before);
                if (v is not null && volt > 0) input[t * Channels + 4 + p] = (float)Math.Clamp(v[p][at] / volt / 1.5, -3, 3);
            }
            input[t * Channels + 3] = Squeeze(sum / before);
        }
        return input;
    }

    private static float Squeeze(double x) => (float)(Math.Sign(x) * Math.Log(1 + Math.Abs(x)) / 1.5);

    private static double[] Resample(double[] x, int length)
    {
        var y = new double[length];
        var ratio = (double)x.Length / length;
        for (var k = 0; k < length; k++)
        {
            double sum = 0;
            if (ratio > 1.5)
            {
                // Faster than needed: the average of the samples that belong together.
                var (a, b) = ((int)(k * ratio), Math.Max((int)(k * ratio) + 1, (int)((k + 1) * ratio)));
                for (var j = a; j < Math.Min(b, x.Length); j++) sum += Finite(x[j]);
                y[k] = sum / (Math.Min(b, x.Length) - a);
                continue;
            }
            var at = Math.Min(k * ratio, x.Length - 1);
            var i = (int)at;
            y[k] = Finite(x[i]) + (at - i) * (Finite(x[Math.Min(i + 1, x.Length - 1)]) - Finite(x[i]));
        }
        return y;
        static double Finite(double v) => double.IsFinite(v) ? v : 0;
    }

    public static WaveAnswer? Ask(NeuralNet net, Wave wave) => Input(wave) is { } input ? Ask(net, input) : null;

    /// <summary>The names of the phases mean nothing for the kind, so all three turns are asked and averaged.</summary>
    public static WaveAnswer Ask(NeuralNet net, float[] input)
    {
        var shares = new double[net.Layers[^1].Out];
        for (var turn = 0; turn < 3; turn++)
        {
            var s = NeuralNet.Shares(net.Run(Turn(input, turn)));
            for (var k = 0; k < shares.Length; k++) shares[k] += s[k] / 3;
        }
        var best = Array.IndexOf(shares, shares.Max());
        return new((WaveKind)best, shares[best], shares);
    }

    public static float[] Turn(float[] input, int turn)
    {
        if (turn == 0) return input;
        var result = (float[])input.Clone();
        for (var t = 0; t < input.Length; t += Channels)
            for (var p = 0; p < 3; p++) (result[t + p], result[t + 4 + p]) = (input[t + (p + turn) % 3], input[t + 4 + (p + turn) % 3]);
        return result;
    }

    public static string Text(this WaveKind kind) => kind switch
    {
        WaveKind.ShortCircuit => L("kratak spoj"),
        WaveKind.Arc => L("električni luk"),
        WaveKind.SelfClearing => L("kratak proboj koji se sam ugasio"),
        WaveKind.TreeContact => L("dodir sa granom ili tlom"),
        WaveKind.Lightning => L("preskok od groma"),
        WaveKind.Inrush => L("uključenje transformatora"),
        WaveKind.MotorStart => L("polazak velikog motora"),
        WaveKind.BrokenConductor => L("prekid provodnika"),
        WaveKind.CapacitorSwitching => L("uključenje kondenzatora"),
        _ => L("obična promena potrošnje"),
    };

    /// <summary>What it means for the people who look at it.</summary>
    public static string Advice(this WaveKind kind) => kind switch
    {
        WaveKind.ShortCircuit => L("Provodnici su spojeni bez luka: na kablu je to najčešće probijena izolacija. Traži mesto kvara pre ponovnog uključenja."),
        WaveKind.Arc => L("Struja je zaravnjena oko nule, kao kod luka: preskok preko izolatora, labav spoj ili oštećena završnica."),
        WaveKind.SelfClearing => L("Ovako se najavljuje kvar na kablu ili spojnici: proboj traje deo periode i sam se ugasi. Zaštita ga obično ne vidi, a pravi kvar često dođe za nekoliko dana ili nedelja. Vredi pregledati kabl."),
        WaveKind.TreeContact => L("Mala i neravnomerna struja: grana na vodu ili provodnik na zemlji. Zaštita može da ne reaguje, a mesto je opasno za ljude."),
        WaveKind.Lightning => L("Kratak nagli impuls pa kvar: verovatno udar groma. Pregledaj odvodnike prenapona i izolatore."),
        WaveKind.Inrush => L("Nema kvara: transformator se magnetiše posle uključenja. Ako je zaštita isključila, proveri njeno podešenje."),
        WaveKind.MotorStart => L("Nema kvara: sve tri faze ravnomerno porastu pa opadaju, kao pri polasku velikog motora."),
        WaveKind.BrokenConductor => L("Struja jedne faze je nestala bez kratkog spoja: prekinut provodnik ili pregoreo osigurač. Provodnik može da leži na zemlji pod naponom."),
        WaveKind.CapacitorSwitching => L("Nema kvara: brza oscilacija koja se smiri za manje od jedne periode, kao pri uključenju kondenzatora."),
        _ => L("Nema kvara: struja se promenila kao pri običnoj promeni potrošnje."),
    };

    /// <summary>Somebody should look at the network because of it.</summary>
    public static bool IsFault(this WaveKind kind) => kind is WaveKind.ShortCircuit or WaveKind.Arc or WaveKind.SelfClearing or WaveKind.TreeContact or WaveKind.Lightning or WaveKind.BrokenConductor;
}

/// <summary>
/// Calculated waveforms of the events that a relay records, with the disorder of a real network: harmonics, noise, unequal phases,
/// an offset, saturated current transformers, recordings without voltages and of any length. They are no replacement for real ones.
/// </summary>
public static class WaveSimulator
{
    /// <param name="hard">Rarer and less clear cases than those used for training: for a stricter check.</param>
    public static Wave Make(WaveKind kind, Random r, bool hard = false)
    {
        double U(double a, double b) => a + r.NextDouble() * (b - a);
        var per = new[] { 20, 32, 40, 64, 80 }[r.Next(5)];
        var cycles = U(8, 24);
        var n = (int)(cycles * per);
        var start = U(hard ? 1.6 : 2.2, Math.Min(6, cycles - 5));
        var load = U(20, 300);
        var angle = U(0, 2 * Math.PI);
        var lag = U(0.05, 0.75);
        var drift = U(0.997, 1.003);
        var (h3, h5, h7) = (U(0, 0.03), U(0, 0.06), U(0, 0.04));
        var noise = U(0.002, hard ? 0.04 : 0.02);
        var unequal = new[] { U(0.85, 1.15), U(0.85, 1.15), U(0.85, 1.15) };
        var i = new[] { new double[n], new double[n], new double[n] };
        var v = new[] { new double[n], new double[n], new double[n] };
        double Phase(int p, double c) => 2 * Math.PI * c * drift + angle - p * 2 * Math.PI / 3;
        double Load(int p, double c, double share = 1) { var x = Phase(p, c) - lag; return share * unequal[p] * load * Math.Sqrt(2) * (Math.Sin(x) + h3 * Math.Sin(3 * x) + h5 * Math.Sin(5 * x) + h7 * Math.Sin(7 * x)); }

        var hit = r.Next(3);
        var count = r.NextDouble() is var q && q < 0.45 ? 1 : q < 0.75 ? 2 : 3;
        bool Hit(int p) => (p - hit + 3) % 3 < count;
        var size = load * Math.Exp(U(Math.Log(hard ? 1.6 : 2.5), Math.Log(40)));
        var lasts = U(2.5, 30);
        var tau = U(0.5, 3.0);
        var slow = U(0.9, 1.45);
        var turnOff = r.NextDouble() < 0.7;
        var small = U(0.15, hard ? 0.8 : 1.4) * load;
        var dip = U(0.03, 0.75);
        // A cable gives way near the top of the voltage and the arc goes out when the current passes through nothing.
        var peakAt = 0.0;
        for (var c = start; c < start + 1; c += 0.005) if (Math.Abs(Math.Sin(Phase(hit, c))) > Math.Abs(Math.Sin(Phase(hit, start + peakAt)))) peakAt = c - start;
        var halves = r.Next(1, hard ? 5 : 4);
        var bursts = r.NextDouble() < 0.3 ? 2 : 1;
        var gapped = U(1.2, 4);
        var decay = U(3, 25);
        var remnant = new[] { U(-0.7, 0.7), U(-0.7, 0.7), U(-0.7, 0.7) };
        var pull = U(1.5, 7);
        var ring = U(5, 16);
        var fade = U(0.12, 0.5);
        var ringSize = load * U(0.8, 8);
        var step = U(0.45, 1.6);
        if (Math.Abs(step - 1) < 0.12) step = 1.3;
        var after = U(0, hard ? 0.35 : 0.12);
        var bump = U(3, 25) * load;
        var arcVoltage = U(0.15, 0.5);
        var saturates = r.NextDouble() < 0.12;
        double wander = 1, tree = 0;

        for (var k = 0; k < n; k++)
        {
            var c = (double)k / per;
            var s = c - start;
            var on = s >= 0;
            if (k % Math.Max(1, per / 2) == 0) (wander, tree) = (U(0.6, 1.15), U(0.25, 1));
            for (var p = 0; p < 3; p++)
            {
                var volts = Math.Sin(Phase(p, c));
                var amps = Load(p, c);
                double Fault(double amount)
                {
                    var x = Phase(p, c) - slow;
                    var offset = Math.Sin(Phase(p, start) - slow) * Math.Exp(-s / tau);
                    return amount * Math.Sqrt(2) * (Math.Sin(x) - offset);
                }
                double Arc(double x)
                {
                    // The current waits near zero until the voltage lights the arc again.
                    var w = Math.Sin(x);
                    return Math.Abs(w) < arcVoltage ? 0.12 * w : Math.Sign(w) * (Math.Abs(w) - arcVoltage * 0.88) / (1 - arcVoltage * 0.88);
                }
                var ended = turnOff && s > lasts;
                switch (kind)
                {
                    case WaveKind.ShortCircuit when on:
                        if (ended) { amps = 0; volts *= 1; }
                        else if (Hit(p)) { amps = amps * 0.3 + Fault(size); volts *= 1 - dip; }
                        break;
                    case WaveKind.Arc when on:
                        if (ended) amps = 0;
                        else if (Hit(p)) { amps = amps * 0.5 + size * Math.Sqrt(2) * wander * Arc(Phase(p, c) - slow * 0.5); volts *= 1 - dip * 0.8; volts += Math.Sign(volts) * 0.05; }
                        break;
                    case WaveKind.SelfClearing when on:
                        for (var b = 0; b < bursts; b++)
                        {
                            var f = s - peakAt - b * gapped;
                            if (p == hit && f >= 0 && f < halves * 0.5) { amps += size * Math.Sqrt(2) * Math.Sin(2 * Math.PI * f) * Math.Sign(Math.Sin(Phase(p, start + peakAt + b * gapped))); volts *= 1 - dip; }
                        }
                        break;
                    case WaveKind.TreeContact when on:
                        if (p == hit)
                        {
                            var w = Arc(Phase(p, c) - 0.1);
                            amps += small * Math.Sqrt(2) * tree * Math.Min(1, 0.25 + s / 6) * (w > 0 ? w : 0.55 * w) * (1 + 0.25 * NeuralNet.Normal(r));
                            volts *= 1 - 0.03 * dip;
                        }
                        break;
                    case WaveKind.Lightning when on:
                        var spike = s < 0.18 ? bump * Math.Exp(-s / 0.045) * (p == hit ? 1 : 0.45) * Math.Sign(remnant[0]) : 0;
                        if (ended) amps = 0;
                        else if (Hit(p)) { amps = amps * 0.4 + Fault(size) * Math.Min(1, s / 0.1); volts *= 1 - dip; }
                        amps += spike;
                        volts += s < 0.18 ? 0.8 * Math.Exp(-s / 0.05) * Math.Sign(remnant[0]) : 0;
                        break;
                    case WaveKind.Inrush when on:
                        // The iron is full only on one side of the wave, so the current comes in pulses to that side.
                        var flux = -Math.Cos(Phase(p, c)) + (Math.Cos(Phase(p, start)) + remnant[p]) * Math.Exp(-s / decay);
                        amps = amps * after + (Math.Abs(flux) > 1.15 ? Math.Sign(flux) * (Math.Abs(flux) - 1.15) * size * 1.6 : 0) + Load(p, c, 0.3);
                        volts *= 1 - 0.1 * dip;
                        break;
                    case WaveKind.MotorStart when on:
                        amps += (pull - 1) * load * Math.Sqrt(2) * (0.35 + 0.65 * Math.Exp(-s / decay)) * Math.Sin(Phase(p, c) - 1.2) * Math.Min(1, s / 0.3);
                        volts *= 1 - 0.12 * dip;
                        break;
                    case WaveKind.BrokenConductor when on:
                        if (p == hit) amps *= after; else amps *= 1 + 0.15 * (step - 1);
                        break;
                    case WaveKind.CapacitorSwitching when on:
                        amps += ringSize * Math.Exp(-s / fade) * Math.Sin(2 * Math.PI * ring * s + p * 2.1) + 0.2 * load * Math.Sqrt(2) * Math.Cos(Phase(p, c));
                        volts += 0.5 * Math.Exp(-s / fade) * Math.Sin(2 * Math.PI * ring * s + p * 2.1);
                        break;
                    case WaveKind.LoadChange when on:
                        amps *= 1 + (step - 1) * Math.Min(1, s / 0.4);
                        break;
                }
                if (saturates && Math.Abs(amps) > 12 * load) amps = Math.Sign(amps) * (12 * load + 0.25 * (Math.Abs(amps) - 12 * load));
                i[p][k] = amps + noise * load * Math.Sqrt(2) * NeuralNet.Normal(r);
                v[p][k] = 1000 * (volts + 0.004 * NeuralNet.Normal(r));
            }
        }
        return new(i[0], i[1], i[2], r.NextDouble() < 0.4 ? null : v, per);
    }

    public static List<Example> Examples(int count, int seed, bool hard = false)
    {
        var kinds = Enum.GetValues<WaveKind>().Length;
        return [.. Enumerable.Range(0, count).AsParallel().AsOrdered().Select(k =>
        {
            var random = new Random(seed * 1_000_003 + k);
            var kind = (WaveKind)(k % kinds);
            return WaveModel.Input(Make(kind, random, hard)) is { } input ? new Example(WaveModel.Turn(input, random.Next(3)), (int)kind) : null;
        }).OfType<Example>()];
    }
}
