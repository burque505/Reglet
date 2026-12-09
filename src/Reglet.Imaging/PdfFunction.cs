using System.Globalization;

namespace Reglet;

/// <summary>
/// PDF functions (ISO 32000-1, 7.10) for shadings and tint transforms (ADR-0053 phase 7c): sampled (type 0, multilinear
/// as poppler interpolates), exponential (type 2), stitching (type 3) and PostScript calculator (type 4). Inputs are
/// clipped to the domain and outputs to the range. Each evaluation charges its work to the page, so that a calculator
/// program or a deep stitching cannot run on unpaid.
/// </summary>
internal abstract class PdfFunction
{
    private const int MaxDepth = 8;
    private const int MaxInputs = 8;
    private const int MaxOutputs = 32;
    private const long MaxSamples = 4_000_000;
    private const int MaxProgram = 10_000;
    private const int MaxStack = 100;

    private const int MaxNodes = 256;

    protected double[] Domain = [];
    protected double[]? Range;

    /// <summary>Charges work to the page.</summary>
    protected Action<long> Spend = _ => { };

    public int Inputs => Domain.Length / 2;

    public abstract int Outputs { get; }

    /// <summary>Evaluates the function; <paramref name="output"/> holds at least <see cref="Outputs"/> values.</summary>
    public void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        Span<double> clipped = stackalloc double[Inputs];
        for (var index = 0; index < clipped.Length; index++)
        {
            var value = index < input.Length && double.IsFinite(input[index]) ? input[index] : Domain[2 * index];
            clipped[index] = Math.Clamp(value, Domain[2 * index], Domain[2 * index + 1]);
        }

        Spend(1 + Outputs);
        Compute(clipped, output);
        for (var index = 0; index < Outputs; index++)
        {
            var value = double.IsFinite(output[index]) ? output[index] : 0;
            output[index] = Range is { } range && 2 * index + 1 < range.Length ? Math.Clamp(value, range[2 * index], range[2 * index + 1]) : value;
        }
    }

    protected abstract void Compute(ReadOnlySpan<double> input, Span<double> output);

    /// <summary>Reads a function, or null when it is missing, damaged or beyond the limits.</summary>
    /// <param name="file">The file it is in.</param>
    /// <param name="value">The function (a dictionary or stream).</param>
    /// <param name="spend">Charges work to the page.</param>
    /// <param name="cache">Functions already read, by their object: a function is read once a page, and a stitching
    /// function that names one function many times reads it once.</param>
    public static PdfFunction? Read(PdfFile file, PdfValue? value, Action<long> spend, Dictionary<object, PdfFunction?>? cache = null)
        => Read(file, value, spend, 0, cache ?? new Dictionary<object, PdfFunction?>(ReferenceEqualityComparer.Instance), new int[1]);

    private static PdfFunction? Read(PdfFile file, PdfValue? value, Action<long> spend, int depth, Dictionary<object, PdfFunction?> cache, int[] nodes)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        try
        {
            var stream = file.GetStream(value);
            var dictionary = stream?.Dictionary ?? file.Dictionary(value);
            if (dictionary is not null && cache.TryGetValue(dictionary, out var known))
            {
                return known;
            }

            // Functions read anew count; one named again is the same function.
            if (++nodes[0] > MaxNodes)
            {
                return null;
            }

            var function = ReadNew(file, stream, dictionary, spend, depth, cache, nodes);
            if (dictionary is not null)
            {
                cache[dictionary] = function;
            }

            return function;
        }
        catch (Exception exception) when (exception is DocumentValidationException or UnsupportedFeatureException or OverflowException or InvalidDataException)
        {
            return null;
        }
    }

    private static PdfFunction? ReadNew(PdfFile file, PdfStreamValue? stream, PdfDictionary? dictionary, Action<long> spend, int depth, Dictionary<object, PdfFunction?> cache, int[] nodes)
    {
        spend(100);
        if (dictionary is null || Numbers(file, dictionary.Get("Domain")) is not { Length: >= 2 } domain || domain.Length % 2 != 0 || domain.Length / 2 > MaxInputs)
        {
            return null;
        }

        for (var index = 0; index < domain.Length; index += 2)
        {
            if (domain[index] > domain[index + 1])
            {
                return null;
            }
        }

        var range = Numbers(file, dictionary.Get("Range"));
        if (range is not null && (range.Length % 2 != 0 || range.Length / 2 > MaxOutputs))
        {
            return null;
        }

        for (var index = 0; range is not null && index < range.Length; index += 2)
        {
            if (range[index] > range[index + 1])
            {
                return null;
            }
        }

        PdfFunction? function = file.Integer(dictionary.Get("FunctionType")) switch
        {
            0 when stream is not null && range is not null => Sampled.Create(file, stream, domain, range, spend),
            2 => Exponential.Create(file, dictionary, domain),
            3 => Stitching.Create(file, dictionary, domain, spend, depth, cache, nodes),
            4 when stream is not null && range is not null => Calculator.Create(Decoded(file, stream, spend), range.Length / 2, spend),
            _ => null,
        };
        if (function is null || function.Outputs is < 1 or > MaxOutputs)
        {
            return null;
        }

        function.Domain = domain;
        function.Range = range;
        function.Spend = spend;
        return function;
    }

    private static byte[] Decoded(PdfFile file, PdfStreamValue stream, Action<long> spend)
    {
        var data = file.DecodeStream(stream);
        spend(data.Length);
        return data;
    }

    /// <summary>One function, or an array of single-output functions combined (as shadings allow).</summary>
    public static PdfFunction? ReadAny(PdfFile file, PdfValue? value, Action<long> spend, Dictionary<object, PdfFunction?>? cache = null)
    {
        if (file.Array(value) is not { } array)
        {
            return Read(file, value, spend, cache);
        }

        if (array.Items.Count is < 1 or > MaxOutputs)
        {
            return null;
        }

        var parts = new PdfFunction[array.Items.Count];
        for (var index = 0; index < parts.Length; index++)
        {
            if (Read(file, array.Items[index], spend, cache) is not { Outputs: 1 } part)
            {
                return null;
            }

            parts[index] = part;
        }

        return new Combined(parts) { Domain = parts[0].Domain, Spend = spend };
    }

    private static double[]? Numbers(PdfFile file, PdfValue? value)
    {
        if (file.Array(value) is not { } array || array.Items.Count > 4 * MaxOutputs)
        {
            return null;
        }

        var numbers = new double[array.Items.Count];
        for (var index = 0; index < numbers.Length; index++)
        {
            if (file.Number(array.Items[index]) is not { } number || !double.IsFinite(number))
            {
                return null;
            }

            numbers[index] = number;
        }

        return numbers;
    }

    private sealed class Combined(PdfFunction[] parts) : PdfFunction
    {
        public override int Outputs => parts.Length;

        protected override void Compute(ReadOnlySpan<double> input, Span<double> output)
        {
            Span<double> one = stackalloc double[1];
            for (var index = 0; index < parts.Length; index++)
            {
                parts[index].Evaluate(input, one);
                output[index] = one[0];
            }
        }
    }

    /// <summary>Type 0: samples on a grid, multilinear between them.</summary>
    private sealed class Sampled : PdfFunction
    {
        private int[] _size = [];
        private double[] _encode = [];
        private double[] _decode = [];
        private double[] _samples = [];
        private int _outputs;

        public override int Outputs => _outputs;

        public static Sampled? Create(PdfFile file, PdfStreamValue stream, double[] domain, double[] range, Action<long> spend)
        {
            var dictionary = stream.Dictionary;
            var inputs = domain.Length / 2;
            var outputs = range.Length / 2;
            var bits = file.Integer(dictionary.Get("BitsPerSample")) ?? 0;
            if (Numbers(file, dictionary.Get("Size")) is not { } size || size.Length != inputs || bits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32))
            {
                return null;
            }

            long count = outputs;
            var sizes = new int[inputs];
            for (var index = 0; index < inputs; index++)
            {
                if (size[index] is < 1 or > MaxSamples)
                {
                    return null;
                }

                sizes[index] = (int)size[index];
                count *= sizes[index];
                if (count > MaxSamples)
                {
                    return null;
                }
            }

            var encode = Numbers(file, dictionary.Get("Encode")) is { } given && given.Length == 2 * inputs
                ? given
                : sizes.SelectMany(value => new double[] { 0, value - 1 }).ToArray();
            var decode = Numbers(file, dictionary.Get("Decode")) is { } decoded && decoded.Length == 2 * outputs ? decoded : range;
            var data = Decoded(file, stream, spend);
            spend(count * 64); // a sample is kept as a double for the whole page: the work limit bounds the memory too
            var samples = new double[count];
            var max = bits == 32 ? uint.MaxValue : (1UL << (int)bits) - 1;
            long bit = 0;
            for (long index = 0; index < count; index++)
            {
                // Data cut short reads as 0.
                ulong raw = 0;
                for (var taken = 0; taken < bits; taken++, bit++)
                {
                    var at = bit >> 3;
                    raw = raw << 1 | (at < data.Length ? (ulong)((data[at] >> (7 - (int)(bit & 7))) & 1) : 0);
                }

                var output = (int)(index % outputs);
                samples[index] = decode[2 * output] + raw * (decode[2 * output + 1] - decode[2 * output]) / max;
            }

            return new Sampled { _size = sizes, _encode = encode, _decode = decode, _samples = samples, _outputs = outputs };
        }

        protected override void Compute(ReadOnlySpan<double> input, Span<double> output)
        {
            var inputs = _size.Length;
            Span<int> low = stackalloc int[inputs];
            Span<double> fraction = stackalloc double[inputs];
            for (var index = 0; index < inputs; index++)
            {
                var (d0, d1) = (Domain[2 * index], Domain[2 * index + 1]);
                var e = d1 == d0 ? _encode[2 * index] : _encode[2 * index] + (input[index] - d0) * (_encode[2 * index + 1] - _encode[2 * index]) / (d1 - d0);
                e = Math.Clamp(e, 0, _size[index] - 1);
                var whole = (int)Math.Floor(e);
                if (whole >= _size[index] - 1 && _size[index] > 1)
                {
                    whole = _size[index] - 2;
                }

                low[index] = Math.Max(whole, 0);
                fraction[index] = _size[index] > 1 ? e - low[index] : 0;
            }

            // Each corner of the cell around the point, weighted by the fractions.
            var corners = 1 << inputs;
            Spend(corners * (long)_outputs);
            for (var component = 0; component < _outputs; component++)
            {
                double sum = 0;
                for (var corner = 0; corner < corners; corner++)
                {
                    double weight = 1;
                    long offset = 0;
                    long stride = 1;
                    for (var index = 0; index < inputs; index++)
                    {
                        var up = (corner >> index & 1) == 1;
                        weight *= up ? fraction[index] : 1 - fraction[index];
                        var at = Math.Min(low[index] + (up ? 1 : 0), _size[index] - 1);
                        offset += at * stride;
                        stride *= _size[index];
                    }

                    if (weight != 0)
                    {
                        sum += weight * _samples[offset * _outputs + component];
                    }
                }

                output[component] = sum;
            }
        }
    }

    /// <summary>Type 2: C0 + x^N · (C1 − C0).</summary>
    private sealed class Exponential : PdfFunction
    {
        private double[] _c0 = [];
        private double[] _c1 = [];
        private double _n;

        public override int Outputs => _c0.Length;

        public static Exponential? Create(PdfFile file, PdfDictionary dictionary, double[] domain)
        {
            var c0 = Numbers(file, dictionary.Get("C0")) ?? [0];
            var c1 = Numbers(file, dictionary.Get("C1")) ?? [1];
            if (file.Number(dictionary.Get("N")) is not { } n || !double.IsFinite(n) || c0.Length != c1.Length || c0.Length == 0 || domain.Length != 2)
            {
                return null;
            }

            return new Exponential { _c0 = c0, _c1 = c1, _n = n };
        }

        protected override void Compute(ReadOnlySpan<double> input, Span<double> output)
        {
            var power = _n == 1 ? input[0] : Math.Pow(input[0], _n);
            for (var index = 0; index < _c0.Length; index++)
            {
                output[index] = _c0[index] + power * (_c1[index] - _c0[index]);
            }
        }
    }

    /// <summary>Type 3: one function for each part of the domain, the input mapped into its own.</summary>
    private sealed class Stitching : PdfFunction
    {
        private PdfFunction[] _functions = [];
        private double[] _bounds = [];
        private double[] _encode = [];

        public override int Outputs => _functions[0].Outputs;

        public static Stitching? Create(PdfFile file, PdfDictionary dictionary, double[] domain, Action<long> spend, int depth, Dictionary<object, PdfFunction?> cache, int[] nodes)
        {
            if (domain.Length != 2 || file.Array(dictionary.Get("Functions")) is not { Items.Count: > 0 and <= 64 } items)
            {
                return null;
            }

            // The bounds and encoding first: the parts are read only for a stitching that can be used.
            var bounds = Numbers(file, dictionary.Get("Bounds")) ?? [];
            var encode = Numbers(file, dictionary.Get("Encode"));
            if (bounds.Length != items.Items.Count - 1 || encode is null || encode.Length != 2 * items.Items.Count)
            {
                return null;
            }

            var functions = new PdfFunction[items.Items.Count];
            for (var index = 0; index < functions.Length; index++)
            {
                if (Read(file, items.Items[index], spend, depth + 1, cache, nodes) is not { Inputs: 1 } function || (index > 0 && function.Outputs != functions[0].Outputs))
                {
                    return null;
                }

                functions[index] = function;
            }

            return new Stitching { _functions = functions, _bounds = bounds, _encode = encode };
        }

        protected override void Compute(ReadOnlySpan<double> input, Span<double> output)
        {
            var x = input[0];
            var part = 0;
            while (part < _bounds.Length && x >= _bounds[part])
            {
                part++;
            }

            Spend(part);

            var low = part == 0 ? Domain[0] : _bounds[part - 1];
            var high = part == _bounds.Length ? Domain[1] : _bounds[part];
            var (e0, e1) = (_encode[2 * part], _encode[2 * part + 1]);
            var mapped = high == low ? e0 : e0 + (x - low) * (e1 - e0) / (high - low);
            _functions[part].Evaluate([mapped], output);
        }
    }

    /// <summary>Type 4: a program of the PostScript calculator language, compiled to steps with jumps.</summary>
    private sealed class Calculator : PdfFunction
    {
        private readonly List<(string Operator, double Value, int Jump)> _steps = [];
        private int _outputs;
        private readonly double[] _stack = new double[MaxStack];
        private readonly double[] _roll = new double[MaxStack];

        public override int Outputs => _outputs;

        public static Calculator? Create(byte[] program, int outputs, Action<long> spend)
        {
            var text = System.Text.Encoding.Latin1.GetString(program);
            var tokens = new List<string>();
            var at = 0;
            while (at < text.Length && tokens.Count <= MaxProgram)
            {
                var c = text[at];
                if (char.IsWhiteSpace(c))
                {
                    at++;
                }
                else if (c is '{' or '}')
                {
                    tokens.Add(c.ToString());
                    at++;
                }
                else if (c == '%')
                {
                    while (at < text.Length && text[at] is not ('\n' or '\r'))
                    {
                        at++;
                    }
                }
                else
                {
                    var start = at;
                    while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not ('{' or '}' or '%'))
                    {
                        at++;
                    }

                    tokens.Add(text[start..at]);
                }
            }

            if (tokens.Count > MaxProgram || tokens.Count < 2 || tokens[0] != "{")
            {
                return null;
            }

            var calculator = new Calculator { _outputs = outputs };
            var position = 1;
            if (!calculator.Compile(tokens, ref position, 0) || position != tokens.Count)
            {
                return null;
            }

            // The outputs are what the range says; the last values on the stack are taken.
            return calculator;
        }

        /// <summary>Compiles a procedure body up to its closing brace; if and ifelse become conditional jumps.</summary>
        private bool Compile(List<string> tokens, ref int position, int depth)
        {
            if (depth > 32)
            {
                return false;
            }

            while (position < tokens.Count)
            {
                var token = tokens[position++];
                if (token == "}")
                {
                    return true;
                }

                if (token == "{")
                {
                    // { a } if   or   { a } { b } ifelse
                    var jumpIfFalse = _steps.Count;
                    _steps.Add(("jumpfalse", 0, 0));
                    if (!Compile(tokens, ref position, depth + 1))
                    {
                        return false;
                    }

                    if (position < tokens.Count && tokens[position] == "{")
                    {
                        position++;
                        var jumpOver = _steps.Count;
                        _steps.Add(("jump", 0, 0));
                        _steps[jumpIfFalse] = ("jumpfalse", 0, _steps.Count);
                        if (!Compile(tokens, ref position, depth + 1) || position >= tokens.Count || tokens[position++] != "ifelse")
                        {
                            return false;
                        }

                        _steps[jumpOver] = ("jump", 0, _steps.Count);
                    }
                    else if (position < tokens.Count && tokens[position++] == "if")
                    {
                        _steps[jumpIfFalse] = ("jumpfalse", 0, _steps.Count);
                    }
                    else
                    {
                        return false;
                    }

                    continue;
                }

                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    _steps.Add(("number", number, 0));
                }
                else if (token is "true" or "false")
                {
                    _steps.Add(("number", token == "true" ? 1 : 0, 0));
                }
                else if (Operators.Contains(token))
                {
                    _steps.Add((token, 0, 0));
                }
                else
                {
                    return false;
                }
            }

            return false;
        }

        private static readonly HashSet<string> Operators =
        [
            "abs", "add", "atan", "ceiling", "cos", "cvi", "cvr", "div", "exp", "floor", "idiv", "ln", "log", "mod", "mul", "neg",
            "round", "sin", "sqrt", "sub", "truncate", "and", "bitshift", "eq", "ge", "gt", "le", "lt", "ne", "not", "or", "xor",
            "copy", "dup", "exch", "index", "pop", "roll",
        ];

        protected override void Compute(ReadOnlySpan<double> input, Span<double> output)
        {
            // Buffers of the function: a page's painter evaluates on one thread.
            var stack = _stack;
            var top = 0;
            foreach (var value in input)
            {
                stack[top++] = value;
            }

            double Pop() => top > 0 ? stack[--top] : 0;
            void Push(double value)
            {
                if (top < MaxStack)
                {
                    stack[top++] = value;
                }
            }

            long Int(double value) => double.IsFinite(value) ? (long)Math.Clamp(Math.Truncate(value), int.MinValue, int.MaxValue) : 0;
            var steps = 0;
            for (var at = 0; at < _steps.Count; at++)
            {
                steps++;
                var (name, number, jump) = _steps[at];
                switch (name)
                {
                    case "number": Push(number); break;
                    case "jumpfalse": if (Pop() == 0) { at = jump - 1; } break;
                    case "jump": at = jump - 1; break;
                    case "abs": Push(Math.Abs(Pop())); break;
                    case "add": { var b = Pop(); Push(Pop() + b); break; }
                    case "sub": { var b = Pop(); Push(Pop() - b); break; }
                    case "mul": { var b = Pop(); Push(Pop() * b); break; }
                    case "div": { var b = Pop(); var a = Pop(); Push(b == 0 ? 0 : a / b); break; }
                    case "idiv": { var b = Int(Pop()); var a = Int(Pop()); Push(b == 0 ? 0 : a / b); break; }
                    case "mod": { var b = Int(Pop()); var a = Int(Pop()); Push(b == 0 ? 0 : a % b); break; }
                    case "atan":
                    {
                        var den = Pop();
                        var angle = Math.Atan2(Pop(), den) * 180 / Math.PI;
                        Push(angle < 0 ? angle + 360 : angle);
                        break;
                    }
                    case "ceiling": Push(Math.Ceiling(Pop())); break;
                    case "floor": Push(Math.Floor(Pop())); break;
                    case "round": Push(Math.Floor(Pop() + 0.5)); break;
                    case "truncate": Push(Math.Truncate(Pop())); break;
                    case "cvi": Push(Int(Pop())); break;
                    case "cvr": break;
                    case "cos": Push(Math.Cos(Pop() * Math.PI / 180)); break;
                    case "sin": Push(Math.Sin(Pop() * Math.PI / 180)); break;
                    case "exp": { var e = Pop(); Push(Math.Pow(Pop(), e)); break; }
                    case "ln": Push(Math.Log(Pop())); break;
                    case "log": Push(Math.Log10(Pop())); break;
                    case "sqrt": Push(Math.Sqrt(Pop())); break;
                    case "neg": Push(-Pop()); break;
                    case "and": { var b = Int(Pop()); Push(Int(Pop()) & b); break; }
                    case "or": { var b = Int(Pop()); Push(Int(Pop()) | b); break; }
                    case "xor": { var b = Int(Pop()); Push(Int(Pop()) ^ b); break; }
                    case "not": { var a = Pop(); Push(a == 0 ? 1 : a == 1 ? 0 : ~Int(a)); break; }
                    case "bitshift": { var s = (int)Math.Clamp(Int(Pop()), -63, 63); var a = Int(Pop()); Push(s >= 0 ? a << s : a >> -s); break; }
                    case "eq": { var b = Pop(); Push(Pop() == b ? 1 : 0); break; }
                    case "ne": { var b = Pop(); Push(Pop() != b ? 1 : 0); break; }
                    case "ge": { var b = Pop(); Push(Pop() >= b ? 1 : 0); break; }
                    case "gt": { var b = Pop(); Push(Pop() > b ? 1 : 0); break; }
                    case "le": { var b = Pop(); Push(Pop() <= b ? 1 : 0); break; }
                    case "lt": { var b = Pop(); Push(Pop() < b ? 1 : 0); break; }
                    case "dup": { var a = Pop(); Push(a); Push(a); break; }
                    case "pop": Pop(); break;
                    case "exch": { var b = Pop(); var a = Pop(); Push(b); Push(a); break; }
                    case "copy":
                    {
                        var n = (int)Math.Clamp(Int(Pop()), 0, top);
                        steps += n;
                        for (var index = 0; index < n; index++)
                        {
                            Push(stack[top - n]);
                        }

                        break;
                    }
                    case "index":
                    {
                        var n = Int(Pop());
                        steps += 1;
                        Push(n >= 0 && n < top ? stack[top - 1 - n] : 0);
                        break;
                    }
                    case "roll":
                    {
                        var j = Int(Pop());
                        var n = (int)Math.Clamp(Int(Pop()), 0, top);
                        if (n > 0)
                        {
                            steps += 2 * n;
                            var shift = (int)(((j % n) + n) % n);
                            var part = _roll;
                            Array.Copy(stack, top - n, part, 0, n);
                            for (var index = 0; index < n; index++)
                            {
                                stack[top - n + (index + shift) % n] = part[index];
                            }
                        }

                        break;
                    }
                }
            }

            Spend(steps);
            for (var index = 0; index < _outputs; index++)
            {
                var from = top - _outputs + index;
                output[index] = from >= 0 ? stack[from] : 0;
            }
        }
    }
}
