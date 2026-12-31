using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SmartGrid.Core.Learning;

/// <summary>One layer. "conv" slides over time, "pool" keeps the average and the largest value of every channel, "dense" connects everything.</summary>
/// <param name="In">Channels, or values for a dense layer.</param>
public sealed record LayerShape(string Kind, int In, int Out, int Kernel = 1, int Stride = 1);

/// <summary>What is known about a trained network, kept in the file with it.</summary>
/// <param name="Accuracy">The part of examples it answered right, on examples it was not trained on.</param>
/// <param name="Source">On what it was trained, for people.</param>
public sealed record NetworkInfo(string Name, int Version, DateTime TrainedAt, int Examples, double Accuracy, string Source);

/// <summary>
/// A small neural network that runs and learns on the processor of the server, without any other library, so that nothing the utility
/// has measured ever has to leave it. Time goes first and channels second, which keeps every window of a convolution together in memory.
/// </summary>
public sealed class NeuralNet
{
    public IReadOnlyList<LayerShape> Layers { get; }
    public float[] Weights { get; }
    public NetworkInfo Info { get; init; } = new("", 0, default, 0, 0, "");
    private readonly int[] _offsets;

    public NeuralNet(IReadOnlyList<LayerShape> layers, float[]? weights = null)
    {
        Layers = layers;
        _offsets = new int[layers.Count];
        var size = 0;
        for (var i = 0; i < layers.Count; i++) (_offsets[i], size) = (size, size + Size(layers[i]));
        if (weights is not null && weights.Length != size) throw new FormatException("The weights do not fit the layers.");
        Weights = weights ?? new float[size];
    }

    private static int Size(LayerShape l) => l.Kind == "pool" ? 0 : l.Out * (l.In * l.Kernel + 1);

    /// <summary>Random beginnings, always the same for a seed.</summary>
    public static NeuralNet Create(IReadOnlyList<LayerShape> layers, int seed)
    {
        var (net, random) = (new NeuralNet(layers), new Random(seed));
        for (var i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            if (l.Kind == "pool") continue;
            var spread = Math.Sqrt(2.0 / (l.In * l.Kernel));
            for (var k = 0; k < l.Out * l.In * l.Kernel; k++) net.Weights[net._offsets[i] + k] = (float)(Normal(random) * spread * (i == layers.Count - 1 ? 0.3 : 1));
        }
        return net;
    }

    public NeuralNet Copy() => new(Layers, [.. Weights]) { Info = Info };

    internal static double Normal(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    /// <summary>The place where one calculation keeps what it needs for learning. Not shared between threads.</summary>
    public sealed class Pass
    {
        internal readonly float[][] Values;
        internal readonly int[] Steps;
        internal readonly int[][] Largest;
        public readonly float[] Slope;
        internal Pass(NeuralNet net) => (Values, Steps, Largest, Slope) = (new float[net.Layers.Count + 1][], new int[net.Layers.Count + 1], new int[net.Layers.Count][], new float[net.Weights.Length]);
    }

    public Pass NewPass() => new(this);

    /// <param name="input">Channel values of the first moment, then of the second…</param>
    public ReadOnlySpan<float> Run(float[] input, Pass pass)
    {
        (pass.Values[0], pass.Steps[0]) = (input, input.Length / Layers[0].In);
        for (var i = 0; i < Layers.Count; i++)
        {
            var (l, x, steps) = (Layers[i], pass.Values[i], pass.Steps[i]);
            if (l.Kind == "pool") { Pool(l, x, steps, pass, i); continue; }
            var after = l.Kind == "dense" ? 1 : (steps - l.Kernel) / l.Stride + 1;
            if (after < 1) throw new ArgumentException("The input is shorter than the network needs.");
            var y = pass.Values[i + 1] is { } old && old.Length == after * l.Out ? old : pass.Values[i + 1] = new float[after * l.Out];
            pass.Steps[i + 1] = after;
            var width = l.In * l.Kernel;
            var weights = Weights.AsSpan(_offsets[i], l.Out * width);
            var bias = Weights.AsSpan(_offsets[i] + l.Out * width, l.Out);
            var last = i == Layers.Count - 1;
            for (var t = 0; t < after; t++)
            {
                var window = x.AsSpan(t * l.Stride * l.In, width);
                for (var o = 0; o < l.Out; o++)
                {
                    var v = Dot(window, weights.Slice(o * width, width)) + bias[o];
                    y[t * l.Out + o] = last || v > 0 ? v : 0.01f * v;
                }
            }
        }
        return pass.Values[^1];
    }

    public float[] Run(float[] input) => Run(input, NewPass()).ToArray();

    private static void Pool(LayerShape l, float[] x, int steps, Pass pass, int i)
    {
        var y = pass.Values[i + 1] ??= new float[2 * l.In];
        var at = pass.Largest[i] ??= new int[l.In];
        pass.Steps[i + 1] = 1;
        for (var c = 0; c < l.In; c++)
        {
            float sum = 0;
            var best = 0;
            for (var t = 0; t < steps; t++)
            {
                var v = x[t * l.In + c];
                sum += v;
                if (v > x[best * l.In + c]) best = t;
            }
            (y[c], y[l.In + c], at[c]) = (sum / steps, x[best * l.In + c], best);
        }
    }

    /// <summary>Adds to the slopes how every weight should change, from how the last values should.</summary>
    public void Learn(Pass pass, float[] outputSlope)
    {
        var g = outputSlope;
        for (var i = Layers.Count - 1; i >= 0; i--)
        {
            var (l, x, y) = (Layers[i], pass.Values[i], pass.Values[i + 1]);
            var back = new float[x.Length];
            if (l.Kind == "pool")
            {
                var steps = pass.Steps[i];
                for (var c = 0; c < l.In; c++)
                {
                    var share = g[c] / steps;
                    for (var t = 0; t < steps; t++) back[t * l.In + c] += share;
                    back[pass.Largest[i][c] * l.In + c] += g[l.In + c];
                }
                g = back;
                continue;
            }
            var width = l.In * l.Kernel;
            var last = i == Layers.Count - 1;
            for (var t = 0; t < pass.Steps[i + 1]; t++)
            {
                var from = t * l.Stride * l.In;
                for (var o = 0; o < l.Out; o++)
                {
                    var s = g[t * l.Out + o];
                    if (!last && y[t * l.Out + o] <= 0) s *= 0.01f;
                    if (s == 0) continue;
                    var at = _offsets[i] + o * width;
                    Add(pass.Slope.AsSpan(at, width), x.AsSpan(from, width), s);
                    pass.Slope[_offsets[i] + l.Out * width + o] += s;
                    if (i > 0) Add(back.AsSpan(from, width), Weights.AsSpan(at, width), s);
                }
            }
            g = back;
        }
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var (sum, i, n) = (Vector<float>.Zero, 0, Vector<float>.Count);
        for (; i <= a.Length - n; i += n) sum += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
        var result = Vector.Sum(sum);
        for (; i < a.Length; i++) result += a[i] * b[i];
        return result;
    }

    private static void Add(Span<float> to, ReadOnlySpan<float> x, float times)
    {
        var (factor, i, n) = (new Vector<float>(times), 0, Vector<float>.Count);
        for (; i <= to.Length - n; i += n) (new Vector<float>(to[i..]) + factor * new Vector<float>(x[i..])).CopyTo(to[i..]);
        for (; i < to.Length; i++) to[i] += times * x[i];
    }

    /// <summary>Turns the last values into parts of one.</summary>
    public static double[] Shares(ReadOnlySpan<float> values)
    {
        var top = double.MinValue;
        foreach (var v in values) top = Math.Max(top, v);
        var result = new double[values.Length];
        double sum = 0;
        for (var i = 0; i < result.Length; i++) sum += result[i] = Math.Exp(values[i] - top);
        for (var i = 0; i < result.Length; i++) result[i] /= sum;
        return result;
    }

    // ---- file --------------------------------------------------------------------------------------

    private sealed record Head(IReadOnlyList<LayerShape> Layers, NetworkInfo Info);

    public byte[] Save()
    {
        var head = JsonSerializer.SerializeToUtf8Bytes(new Head(Layers, Info));
        return [.. BitConverter.GetBytes(head.Length), .. head, .. MemoryMarshal.AsBytes(Weights.AsSpan())];
    }

    public static NeuralNet Load(byte[] file)
    {
        var length = file.Length > 4 ? BitConverter.ToInt32(file) : -1;
        if (length <= 0 || length > file.Length - 4) throw new FormatException("This is not a network.");
        var head = JsonSerializer.Deserialize<Head>(file.AsSpan(4, length)) ?? throw new FormatException("This is not a network.");
        return new(head.Layers, MemoryMarshal.Cast<byte, float>(file.AsSpan(4 + length)).ToArray()) { Info = head.Info };
    }

    /// <summary>The network that comes with the program.</summary>
    public static NeuralNet Shipped(string name)
    {
        using var stream = typeof(NeuralNet).Assembly.GetManifestResourceStream($"SmartGrid.Core.Learning.Weights.{name}.net") ?? throw new InvalidOperationException($"The network {name} is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Load(copy.ToArray());
    }
}

/// <summary>One example: what the network sees, which answer is right, and how much it counts.</summary>
public sealed record Example(float[] Input, int Label, float Weight = 1);

/// <summary>Teaches a network, on all processors.</summary>
public static class Trainer
{
    private const int Batch = 32;

    /// <param name="slope">For the last values and the number of the example: how the last values should change. Returns the loss.</param>
    public static double Run(NeuralNet net, IReadOnlyList<float[]> inputs, Func<ReadOnlyMemory<float>, int, float[], double> slope, int epochs, double rate, int seed,
        Action<int, double>? report = null, CancellationToken cancel = default)
    {
        var (first, second, step) = (new float[net.Weights.Length], new float[net.Weights.Length], 0);
        var random = new Random(seed);
        var order = Enumerable.Range(0, inputs.Count).ToArray();
        var workers = Math.Max(1, Math.Min(Environment.ProcessorCount - 2, 8));
        var passes = Enumerable.Range(0, workers).Select(_ => net.NewPass()).ToArray();
        var total = Math.Max(1, epochs * (inputs.Count + Batch - 1) / Batch);
        double loss = 0;
        for (var epoch = 0; epoch < epochs; epoch++)
        {
            random.Shuffle(order);
            loss = 0;
            for (var from = 0; from < order.Length; from += Batch)
            {
                cancel.ThrowIfCancellationRequested();
                var count = Math.Min(Batch, order.Length - from);
                var losses = new double[workers];
                Parallel.For(0, workers, w =>
                {
                    var pass = passes[w];
                    Array.Clear(pass.Slope);
                    for (var i = w; i < count; i += workers)
                    {
                        var example = order[from + i];
                        net.Run(inputs[example], pass);
                        var values = pass.Values[^1];
                        var g = new float[values.Length];
                        losses[w] += slope(values, example, g);
                        net.Learn(pass, g);
                    }
                });
                step++;
                loss += losses.Sum();
                // Adam, with a rate that falls to nothing at the end.
                var speed = rate * 0.5 * (1 + Math.Cos(Math.PI * Math.Min(1, (double)step / total))) + rate * 0.02;
                var (c1, c2) = (1 - Math.Pow(0.9, step), 1 - Math.Pow(0.999, step));
                var pace = (float)(speed / c1);
                for (var k = 0; k < net.Weights.Length; k++)
                {
                    float g = 0;
                    foreach (var p in passes) g += p.Slope[k];
                    g /= count;
                    first[k] = 0.9f * first[k] + 0.1f * g;
                    second[k] = 0.999f * second[k] + 0.001f * g * g;
                    net.Weights[k] -= pace * first[k] / (MathF.Sqrt(second[k] / (float)c2) + 1e-7f) + (float)speed * 1e-3f * net.Weights[k];
                }
            }
            report?.Invoke(epoch + 1, loss / order.Length);
        }
        return loss / Math.Max(1, order.Length);
    }

    public static double Classify(NeuralNet net, IReadOnlyList<Example> examples, int epochs, double rate, int seed, Action<int, double>? report = null, CancellationToken cancel = default) =>
        Run(net, [.. examples.Select(e => e.Input)], (values, i, g) =>
        {
            var (shares, e) = (NeuralNet.Shares(values.Span), examples[i]);
            for (var k = 0; k < shares.Length; k++) g[k] = e.Weight * (float)(shares[k] - (k == e.Label ? 1 : 0));
            return -e.Weight * Math.Log(Math.Max(1e-12, shares[e.Label]));
        }, epochs, rate, seed, report, cancel);

    /// <summary>How many of every kind were answered how: first the right answer, then the given one.</summary>
    public static int[,] Score(NeuralNet net, IReadOnlyList<Example> examples)
    {
        var kinds = net.Layers[^1].Out;
        var table = new int[kinds, kinds];
        var answers = examples.AsParallel().AsOrdered().Select(e => { var v = net.Run(e.Input); return Array.IndexOf(v, v.Max()); }).ToArray();
        for (var i = 0; i < answers.Length; i++) table[examples[i].Label, answers[i]]++;
        return table;
    }

    public static double Accuracy(int[,] table)
    {
        double right = 0, all = 0;
        for (var i = 0; i < table.GetLength(0); i++) for (var j = 0; j < table.GetLength(1); j++) (right, all) = (right + (i == j ? table[i, j] : 0), all + table[i, j]);
        return all > 0 ? right / all : 0;
    }
}
