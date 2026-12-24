// The script ScriptMemoryChecks runs: every step reads and changes state only kept in memory, and
// returns a line. Two copies that hold the same memory return the same lines.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game.ModAPI.Ingame.Utilities;
using VRage.Scripting.MemorySafeTypes;
using VRageMath;

public class Program : MyGridProgram
{
    enum Mode : byte
    {
        Off,
        Fly,
        Dock,
    }

    class Point
    {
        public Vector3D At;
        public Point Next;
        public string Name;

        public override int GetHashCode() => Name.GetHashCode();

        public override bool Equals(object other) => other is Point p && p.Name == Name;
    }

    struct Pid
    {
        public double Sum,
            Last;
        public double? Limit;

        public double Step(double error)
        {
            Sum += error;
            double result = 0.5 * error + 0.1 * Sum + (error - Last);
            Last = error;
            return Limit.HasValue ? Math.Min(result, Limit.Value) : result;
        }
    }

    class Counts : Dictionary<string, int>
    {
        public int Total;

        public void Add1(string key)
        {
            int n;
            TryGetValue(key, out n);
            this[key] = n + 1;
            Total++;
        }
    }

    class Ring<T>
    {
        readonly T[] items = new T[5];
        int at;

        public void Put(T item) => items[at++ % 5] = item;

        public string Show() => string.Join("/", items) + at;
    }

    static readonly List<string> Log = new MemorySafeList<string>();
    static readonly int[] Table = { 1, 2, 3 };
    static readonly Dictionary<string, Mode> Modes = new Dictionary<string, Mode>
    {
        ["off"] = Mode.Off,
    };
    static int runs;
    static Point last;

    Mode mode;
    Pid pid = new Pid { Limit = 3 };
    readonly List<Point> route = new MemorySafeList<Point>();
    readonly Dictionary<Point, double> costs = new MemorySafeDictionary<Point, double>();
    readonly Dictionary<string, Action<string>> commands = new Dictionary<string, Action<string>>(
        StringComparer.OrdinalIgnoreCase
    );
    readonly HashSet<string> seen = new MemorySafeHashSet<string>();
    readonly Queue<int> queue = new MemorySafeQueue<int>();
    readonly Stack<Vector3I> stack = new MemorySafeStack<Vector3I>();
    readonly LinkedList<string> chain = new MemorySafeLinkedList<string>();
    readonly SortedDictionary<string, int> sorted = new MemorySafeSortedDictionary<string, int>();
    readonly SortedSet<int> ordered = new SortedSet<int>();
    readonly SortedList<int, string> slots = new SortedList<int, string>();
    readonly Counts counts = new Counts();
    readonly Ring<string> ring = new Ring<string>();
    readonly StringBuilder text = new StringBuilder("start ");
    readonly MemorySafeStringBuilder safeText = new MemorySafeStringBuilder();
    readonly Random random = new Random(42);
    readonly Random unseeded = new Random();
    readonly Regex number = new Regex(@"\d+", RegexOptions.RightToLeft);
    readonly MyIni ini = new MyIni();
    readonly double[,] grid = new double[2, 3];
    readonly object[] mixed = { 7, "seven", 7.5m, Mode.Dock, null, typeof(Point) };
    ImmutableArray<int> frozen = ImmutableArray.Create(1, 2, 3);
    MyTuple<string, long> tuple = MyTuple.Create("t", 5L);
    Tuple<Point, int> pair;
    MatrixD matrix = MatrixD.Identity;
    DateTime started = new DateTime(2026, 1, 1);
    TimeSpan elapsed;
    IEnumerator<string> job;
    IEnumerator<KeyValuePair<Point, double>> walk;
    Func<double, double> law;
    Func<string, bool> empty = string.IsNullOrEmpty;
    Action all;
    Point current;
    string echoed = "";

    public Program()
    {
        runs = 100;
        for (int i = 0; i < 6; i++)
        {
            var point = new Point { At = new Vector3D(i, i * i, -i), Name = "wp" + i };
            if (current != null)
                current.Next = point;
            else
                last = point;
            current = point;
            route.Add(point);
            costs[point] = i * 1.5;
        }
        // Holes in the hash tables: their slots are not in the order of the entries.
        costs.Remove(route[2]);
        costs[new Point { Name = "late" }] = 9;
        for (int i = 0; i < 9; i++)
            seen.Add("s" + i);
        seen.Remove("s4");
        current.Next = route[0];
        current = route[0];
        pair = Tuple.Create(current, 3);
        double gain = 2;
        law = x => gain * x + (gain += 0.25);
        commands["Fly"] = name =>
        {
            mode = Mode.Fly;
            text.Append(name);
        };
        commands["dock"] = Dock;
        all += () => runs++;
        all += Tick;
        ini.TryParse("[flight]\nspeed=12\n");
        Echo = line => echoed += line.Length;
        Runtime.UpdateFrequency = UpdateFrequency.Update10;
        job = Fly().GetEnumerator();
        walk = costs.GetEnumerator();
    }

    void Dock(string name)
    {
        mode = Mode.Dock;
        chain.AddLast(name);
    }

    void Tick()
    {
        elapsed += TimeSpan.FromSeconds(1.5);
        Table[runs % 3] += runs;
    }

    IEnumerable<string> Fly()
    {
        int leg = 0;
        while (true)
        {
            foreach (var entry in costs)
            {
                leg++;
                yield return leg + ":" + entry.Key.Name + "=" + entry.Value;
            }
            foreach (var point in route.Where(p => p.At.Y > leg % 9).OrderByDescending(p => p.At.Z))
                yield return "far " + point.Name;
            foreach (var name in seen)
                if (name.Length > 1)
                    yield return name;
        }
    }

    public string Step()
    {
        all();
        if (!job.MoveNext())
            return "ended";
        if (!walk.MoveNext())
            walk = costs.GetEnumerator();
        commands[runs % 2 == 0 ? "FLY" : "DOCK"]("n" + runs % 7);
        current = current.Next;
        last = current;
        double error = pid.Step(Math.Sin(runs)) + law(current.At.X);
        matrix *= MatrixD.CreateRotationY(error);
        counts.Add1(current.Name);
        ring.Put(current.Name);
        queue.Enqueue(runs);
        if (queue.Count > 4)
            stack.Push(new Vector3I(queue.Dequeue()));
        sorted[current.Name + runs % 4] = runs;
        ordered.Add(runs * 7 % 11);
        slots[runs * 5 % 13] = current.Name;
        grid[runs % 2, runs % 3] += error;
        ini.Set("flight", "speed", ini.Get("flight", "speed").ToInt32() + 1);
        safeText.Append(runs % 10);
        Modes[current.Name] = mode;
        Log.Add(number.Match("a12b" + runs).Value);
        frozen = frozen.Add(runs);
        tuple.Item2 += runs;
        mixed[4] = current;
        Echo(current.Name);
        return string.Join(
            "|",
            runs,
            mode,
            job.Current,
            walk.Current.Key?.Name,
            error,
            matrix.M11,
            counts.Total,
            string.Join(",", counts.Select(c => c.Key + c.Value)),
            ring.Show(),
            string.Join(",", queue),
            stack.Count == 0 ? "" : stack.Peek().ToString(),
            string.Join(",", chain),
            string.Join(",", sorted),
            string.Join(",", ordered),
            string.Join(",", slots),
            grid[1, 2],
            ini.ToString().Replace('\n', ' '),
            safeText,
            text,
            string.Join(",", Modes),
            string.Join(",", Log),
            string.Join(",", Table),
            string.Join(",", frozen),
            tuple.Item2,
            string.Join(",", mixed),
            echoed,
            elapsed,
            started,
            empty(""),
            pair.Item1 == route[0],
            costs.ContainsKey(route[3]),
            costs.ContainsKey(new Point { Name = "wp4" }),
            random.Next(),
            unseeded.Next(),
            last == current,
            ReferenceEquals(mixed[4], current)
        );
    }

    public void Main() { }
}
