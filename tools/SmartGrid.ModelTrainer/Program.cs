// Trains the small networks that come with the program, from calculated examples.
//   dotnet run -c Release --project tools/SmartGrid.ModelTrainer -- wave|meter [examples] [epochs]
using System.Diagnostics;
using SmartGrid.Core.Learning;

var name = args.ElementAtOrDefault(0) ?? "wave";
var count = int.TryParse(args.ElementAtOrDefault(1), out var c) ? c : 20000;
var epochs = int.TryParse(args.ElementAtOrDefault(2), out var e) ? e : 12;
var watch = Stopwatch.StartNew();
var (shape, kinds, make) = name == "wave"
    ? (WaveModel.Shape, Enum.GetNames<WaveKind>(), (Func<int, int, bool, List<Example>>)WaveSimulator.Examples)
    : (MeterModel.Shape, Enum.GetNames<MeterKind>(), MeterSimulator.Examples);
var train = make(count, 1, false);
// A third of what it learns from is harder, so that it does not only know the textbook.
train.AddRange(make(count / 2, 2, true));
var (check, hard) = (make(3000, 77, false), make(3000, 78, true));
Console.WriteLine($"{name}: {train.Count} examples in {watch.Elapsed.TotalSeconds:0} s");
var net = NeuralNet.Create(shape, 3);
Console.WriteLine($"{net.Weights.Length} weights");
Trainer.Classify(net, train, epochs, 2e-3, 5, (n, loss) => Console.WriteLine($"  {n}/{epochs} loss {loss:0.000}  {watch.Elapsed.TotalSeconds:0} s"));
var (usual, strict) = (Trainer.Score(net, check), Trainer.Score(net, hard));
Console.WriteLine($"right: usual cases {Trainer.Accuracy(usual):0.0%}, harder cases {Trainer.Accuracy(strict):0.0%}");
Console.WriteLine("harder cases, by kind (right answer → given answers)");
for (var i = 0; i < kinds.Length; i++)
{
    var all = Enumerable.Range(0, kinds.Length).Sum(j => strict[i, j]);
    Console.WriteLine($"  {kinds[i],-20} {strict[i, i] / (double)all,6:0.0%}  " + string.Join(", ", Enumerable.Range(0, kinds.Length).Where(j => j != i && strict[i, j] > 0).OrderByDescending(j => strict[i, j]).Take(3).Select(j => $"{kinds[j]} {strict[i, j]}")));
}
var saved = new NeuralNet(net.Layers, net.Weights) { Info = new(name, 1, DateTime.UtcNow, train.Count, Math.Round(Trainer.Accuracy(strict), 4), "simulated") };
var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "SmartGrid.Core", "Learning", "Weights");
File.WriteAllBytes(Path.GetFullPath(Path.Combine(folder, name + ".net")), saved.Save());
Console.WriteLine($"saved, {watch.Elapsed.TotalSeconds:0} s");
