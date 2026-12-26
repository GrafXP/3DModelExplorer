using System.Numerics;
using System.Text;

namespace ModelExplorer.Geometry.Gcode;

/// <summary>
/// Reads G-code for 3D printers into the lines of plastic it lays down.
/// </summary>
/// <remarks>
/// <para>G-code is a program: where a move starts depends on every line before it, so
/// unlike binary STL this cannot be parsed in parallel. Instead it reads bytes, not
/// strings, in one pass and allocates nothing per line; what it is slowest at is
/// waiting for the disk.</para>
/// <para>The moves themselves are standard, what they are for is not: layers, line
/// types and widths are only in comments, and every slicer writes its own. Those of
/// PrusaSlicer and its relatives (SuperSlicer, OrcaSlicer, Bambu Studio), Cura,
/// Simplify3D, ideaMaker and IceSL are understood. Without them, layers come from
/// the height of the moves and widths from the amount of filament pushed.</para>
/// </remarks>
public static class GcodeReader
{
    private const int BufferSize = 1 << 20;

    /// <summary>How far an arc's chords may stray from it, in millimetres.</summary>
    private const double ArcTolerance = 0.01;

    public static ToolpathData Read(string path, CancellationToken cancellationToken = default, IProgress<float>? progress = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 0, FileOptions.SequentialScan);
        return Read(stream, Path.GetFileName(path), cancellationToken, progress);
    }

    /// <summary>Reads a seekable stream. <paramref name="name"/> is used in error messages.</summary>
    public static ToolpathData Read(Stream stream, string name, CancellationToken cancellationToken = default, IProgress<float>? progress = null)
    {
        if (stream.Length == 0)
        {
            throw new GeometryFormatException($"'{name}' is empty.");
        }

        var parser = new Parser(stream.Length, drawEveryMove: false);
        Feed(stream, parser, cancellationToken, progress);
        if (parser.MoveCount == 0 && parser.HasFeedMoves)
        {
            // Nothing is extruded: a laser, plotter or milling program. Its working
            // moves are what there is to see.
            stream.Position = 0;
            parser = new Parser(stream.Length, drawEveryMove: true);
            Feed(stream, parser, cancellationToken, progress);
        }

        return parser.MoveCount > 0
            ? parser.Finish()
            : throw new GeometryFormatException($"'{name}' contains no printing moves — not a readable G-code file.");
    }

    private static void Feed(Stream stream, Parser parser, CancellationToken cancellationToken, IProgress<float>? progress)
    {
        long total = stream.Length, done = 0;
        var buffer = new byte[BufferSize];
        var held = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, held, buffer.Length - held);
            var filled = held + read;
            var start = 0;
            while (true)
            {
                var length = buffer.AsSpan(start, filled - start).IndexOf((byte)'\n');
                if (length < 0)
                {
                    break;
                }

                parser.Line(buffer.AsSpan(start, length));
                start += length + 1;
            }

            if (read == 0)
            {
                parser.Line(buffer.AsSpan(start, filled - start));
                return;
            }

            done += read;
            progress?.Report(Math.Min(done / (float)total, 1));
            held = filled - start;
            if (held == buffer.Length)
            {
                // A megabyte without a line break is not G-code; drop it and go on, so
                // that a binary file ends in "no printing moves" and not in an overflow.
                held = 0;
            }

            buffer.AsSpan(start, held).CopyTo(buffer);
        }
    }

    /// <summary>The state of the printer as the program runs.</summary>
    private sealed class Parser
    {
        /// <summary>Exactly representable powers, so a number's last digit is not lost to repeated scaling.</summary>
        private static readonly double[] PowersOfTen =
            [1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18];

        private readonly bool _drawEveryMove;
        private readonly List<ToolpathLayer> _layers = [];
        private ToolpathPoint[] _points;
        private int _count;

        // Machine coordinates in millimetres. G92 renames the current position; the
        // offsets are what to add to the program's numbers to get back to the machine's.
        private double _x, _y, _z;
        private double _offsetX, _offsetY, _offsetZ;
        private double _e;
        private bool _relative, _relativeE;
        private double _unit = 1;
        private double _filamentArea = Math.PI * 1.75 * 1.75 / 4;

        private ToolpathRole _role = ToolpathRole.Custom;
        private float _commentWidth, _commentHeight;

        private bool _markers;
        private bool _layerPending = true;
        private bool _penDown;
        private int _layerStart;
        private float _layerZ, _layerTop, _layerHeight;
        private bool _inLayer;

        public Parser(long length, bool drawEveryMove)
        {
            _drawEveryMove = drawEveryMove;

            // Slicers average some 30 bytes per move, comments and all.
            _points = new ToolpathPoint[Math.Clamp(length / 30, 256, 1 << 24)];
        }

        public int MoveCount { get; private set; }

        /// <summary>Whether the program moves in a straight line or an arc at working speed at all.</summary>
        public bool HasFeedMoves { get; private set; }

        public void Line(ReadOnlySpan<byte> line)
        {
            var i = 0;
            SkipBlanks(line, ref i);
            if (i < line.Length && (line[i] | 0x20) == 'n')
            {
                // A line number, which some hosts add.
                i++;
                TryNumber(line, ref i, out _);
                SkipBlanks(line, ref i);
            }

            if (i >= line.Length)
            {
                return;
            }

            switch (line[i])
            {
                case (byte)';':
                    Comment(line[(i + 1)..]);
                    return;
                case (byte)'G' or (byte)'g':
                    i++;
                    if (TryNumber(line, ref i, out var g))
                    {
                        Move(g, line[i..]);
                    }

                    return;
                case (byte)'M' or (byte)'m':
                    i++;
                    if (TryNumber(line, ref i, out var m) && m is 82 or 83)
                    {
                        _relativeE = m == 83;
                    }

                    return;
            }
        }

        public ToolpathData Finish()
        {
            CloseLayer();
            Array.Resize(ref _points, _count);
            if (!_markers && _role == ToolpathRole.Custom)
            {
                // No comment ever said otherwise, so nothing is known to be start code.
                Relabel(ToolpathRole.Custom, ToolpathRole.Unknown);
            }

            if (_drawEveryMove)
            {
                SizeForPlot();
            }

            return new ToolpathData(_points, [.. _layers]);
        }

        // -------------------------------------------------------------- commands

        private void Move(double command, ReadOnlySpan<byte> words)
        {
            switch (command)
            {
                case 0 or 1 or 2 or 3:
                    Travel((int)command, words);
                    break;
                case 20:
                    _unit = 25.4;
                    break;
                case 21:
                    _unit = 1;
                    break;
                case 28:
                    Home(words);
                    break;
                case 90:
                    _relative = false;
                    break;
                case 91:
                    _relative = true;
                    break;
                case 92:
                    SetPosition(words);
                    break;
            }
        }

        private void Travel(int kind, ReadOnlySpan<byte> words)
        {
            var (x, y, z) = (_x, _y, _z);
            var extruded = 0.0;
            double centerX = 0, centerY = 0, radius = 0;
            var i = 0;
            while (NextWord(words, ref i, out var letter, out var value))
            {
                switch (letter)
                {
                    case 'x':
                        x = _relative ? _x + (value * _unit) : (value * _unit) + _offsetX;
                        break;
                    case 'y':
                        y = _relative ? _y + (value * _unit) : (value * _unit) + _offsetY;
                        break;
                    case 'z':
                        z = _relative ? _z + (value * _unit) : (value * _unit) + _offsetZ;
                        break;
                    case 'e':
                        var e = value * _unit;
                        if (_relative || _relativeE)
                        {
                            extruded = e;
                            _e += e;
                        }
                        else
                        {
                            extruded = e - _e;
                            _e = e;
                        }

                        break;
                    case 'i':
                        centerX = value * _unit;
                        break;
                    case 'j':
                        centerY = value * _unit;
                        break;
                    case 'r':
                        radius = value * _unit;
                        break;
                }
            }

            HasFeedMoves |= kind != 0 && (x != _x || y != _y);
            var draws = _drawEveryMove ? kind != 0 : extruded > 0;
            if (kind >= 2)
            {
                Arc(x, y, z, centerX, centerY, radius, clockwise: kind == 2, draws, extruded);
            }
            else
            {
                To(x, y, z, draws, extruded);
            }
        }

        private void To(double x, double y, double z, bool draws, double extruded)
        {
            var length = Math.Sqrt(((x - _x) * (x - _x)) + ((y - _y) * (y - _y)) + ((z - _z) * (z - _z)));
            if (!draws)
            {
                _penDown &= length == 0;
            }
            else if (length > 1e-4)
            {
                // Anything shorter is lost in single precision; the next bead starts
                // a tenth of a micrometre early instead.
                Draw(new Vector3((float)x, (float)y, (float)z), length, extruded);
            }

            (_x, _y, _z) = (x, y, z);
        }

        /// <summary>
        /// An arc in the XY plane, as chords. The centre is given relative to the start
        /// (I, J) or, less often, by the radius alone.
        /// </summary>
        private void Arc(double x, double y, double z, double i, double j, double radius, bool clockwise, bool draws, double extruded)
        {
            if (radius != 0 && i == 0 && j == 0)
            {
                // The centre is on the perpendicular bisector of the chord; which side
                // follows from the direction, and a negative radius means the long way.
                var chordX = x - _x;
                var chordY = y - _y;
                var chord = Math.Sqrt((chordX * chordX) + (chordY * chordY));
                if (chord > 0)
                {
                    var height = Math.Sqrt(Math.Max(0, (radius * radius) - (chord * chord / 4)));
                    var side = clockwise == radius > 0 ? 1 : -1;
                    i = (chordX / 2) + (side * height * chordY / chord);
                    j = (chordY / 2) - (side * height * chordX / chord);
                }
            }

            var r = Math.Sqrt((i * i) + (j * j));
            if (r < 1e-6 || !double.IsFinite(r))
            {
                To(x, y, z, draws, extruded);
                return;
            }

            var (centerX, centerY) = (_x + i, _y + j);
            var from = Math.Atan2(-j, -i);
            var sweep = Math.Atan2(y - centerY, x - centerX) - from;
            var full = Math.Abs(x - _x) < 1e-6 && Math.Abs(y - _y) < 1e-6;
            if (clockwise)
            {
                sweep = full ? -Math.Tau : sweep >= 0 ? sweep - Math.Tau : sweep;
            }
            else
            {
                sweep = full ? Math.Tau : sweep <= 0 ? sweep + Math.Tau : sweep;
            }

            var step = 2 * Math.Acos(1 - Math.Min(ArcTolerance / r, 0.5));
            var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) / step), 1, 720);
            var startZ = _z;
            for (var k = 1; k < steps; k++)
            {
                var share = (double)k / steps;
                var (sin, cos) = Math.SinCos(from + (sweep * share));
                To(centerX + (r * cos), centerY + (r * sin), startZ + ((z - startZ) * share), draws, extruded / steps);
            }

            To(x, y, z, draws, extruded / steps);
        }

        private void Home(ReadOnlySpan<byte> words)
        {
            var (x, y, z) = (false, false, false);
            var i = 0;
            SkipBlanks(words, ref i);
            while (i < words.Length && words[i] is not ((byte)';' or (byte)'('))
            {
                x |= (words[i] | 0x20) == 'x';
                y |= (words[i] | 0x20) == 'y';
                z |= (words[i] | 0x20) == 'z';
                i++;
            }

            var all = !x && !y && !z;
            if (x || all)
            {
                _x = _offsetX = 0;
            }

            if (y || all)
            {
                _y = _offsetY = 0;
            }

            if (z || all)
            {
                _z = _offsetZ = 0;
            }

            _penDown = false;
        }

        private void SetPosition(ReadOnlySpan<byte> words)
        {
            var i = 0;
            while (NextWord(words, ref i, out var letter, out var value))
            {
                switch (letter)
                {
                    case 'x':
                        _offsetX = _x - (value * _unit);
                        break;
                    case 'y':
                        _offsetY = _y - (value * _unit);
                        break;
                    case 'z':
                        _offsetZ = _z - (value * _unit);
                        break;
                    case 'e':
                        _e = value * _unit;
                        break;
                }
            }
        }

        // -------------------------------------------------------------- beads and layers

        private void Draw(Vector3 end, double length, double extruded)
        {
            if (!float.IsFinite(end.X) || !float.IsFinite(end.Y) || !float.IsFinite(end.Z))
            {
                return;
            }

            // Without comments that mark layers, a change of height is a new one. The
            // threshold keeps a spiral vase, which rises all the time, from becoming
            // a layer per move.
            if (_layerPending || (!_markers && Math.Abs(end.Z - _layerZ) > 0.03f))
            {
                OpenLayer(end.Z);
            }

            if (!_penDown || _count == 0)
            {
                Add(new ToolpathPoint(new Vector3((float)_x, (float)_y, (float)_z)));
                _penDown = true;
            }

            var height = _commentHeight > 0 ? _commentHeight : _layerHeight;
            var width = _commentWidth;
            if (width <= 0)
            {
                // A bead is a rectangle with round sides: area = h·(w - h) + π·h²/4.
                var area = extruded * _filamentArea / length;
                width = (float)((area / height) + (height * (1 - (Math.PI / 4))));
                width = Math.Clamp(width, height * 0.5f, MathF.Max(height * 8, 2));
            }

            Add(new ToolpathPoint(end, width, height, _role));
            MoveCount++;
            _layerTop = MathF.Max(_layerTop, end.Z);
        }

        private void Add(ToolpathPoint point)
        {
            if (_count == _points.Length)
            {
                Array.Resize(ref _points, checked(_points.Length * 2));
            }

            _points[_count++] = point;
        }

        private void OpenLayer(float z)
        {
            CloseLayer();
            var height = z - _layerZ;
            if (!_inLayer || height < 0)
            {
                height = z; // the first layer of a print, or of the next object on the bed
            }

            if (height is >= 0.02f and <= 2f)
            {
                _layerHeight = height;
            }
            else if (_layerHeight <= 0)
            {
                _layerHeight = 0.2f;
            }

            _layerZ = _layerTop = z;
            _layerStart = _count;
            _layerPending = false;
            _inLayer = true;
        }

        private void CloseLayer()
        {
            if (_inLayer && _count > _layerStart)
            {
                _layers.Add(new ToolpathLayer(_layerStart, _count - _layerStart, _layerTop));
            }
        }

        /// <summary>A comment announced a new layer. It begins with the next bead, not here: travel moves come first.</summary>
        private void MarkLayer()
        {
            if (!_markers)
            {
                // Purge lines were taken for layers so far. They join the first real one.
                _markers = true;
                _layers.Clear();
                _inLayer = false;
                if (_role == ToolpathRole.Custom)
                {
                    _role = ToolpathRole.Unknown;
                }
            }

            _layerPending = true;
        }

        private void Relabel(ToolpathRole from, ToolpathRole to)
        {
            foreach (ref var point in _points.AsSpan())
            {
                if (point.IsDrawn && point.Role == from)
                {
                    point = point.WithRole(to);
                }
            }
        }

        /// <summary>A plotted line has no width of its own: thin against the drawing, whatever its size.</summary>
        private void SizeForPlot()
        {
            var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
            foreach (var point in _points)
            {
                min = Vector3.Min(min, point.Position);
                max = Vector3.Max(max, point.Position);
            }

            var size = Math.Clamp((max - min).Length() / 500, 0.05f, 2);
            foreach (ref var point in _points.AsSpan())
            {
                if (point.IsDrawn)
                {
                    point = point.WithSize(size, size);
                }
            }
        }

        // -------------------------------------------------------------- comments

        private void Comment(ReadOnlySpan<byte> text)
        {
            var i = 0;
            while (i < text.Length && text[i] is (byte)' ' or (byte)'<')
            {
                i++;
            }

            text = text[i..].TrimEnd(" \r\t>"u8);
            if (text.IsEmpty)
            {
                return;
            }

            // Most comments are settings or an embedded picture: the first letter rules them out.
            switch (text[0] | 0x20)
            {
                case 't':
                    if (After(text, "TYPE:"u8, out var type))
                    {
                        SetRole(type);
                    }
                    else if (After(text, "tool H"u8, out var tool))
                    {
                        // Simplify3D: "; tool H0.200 W0.400"
                        TrySize(tool, ref _commentHeight);
                        var w = tool.IndexOf((byte)'W');
                        if (w >= 0)
                        {
                            TrySize(tool[(w + 1)..], ref _commentWidth);
                        }
                    }

                    break;
                case 'f':
                    if (After(text, "FEATURE:"u8, out var feature) || After(text, "feature "u8, out feature))
                    {
                        SetRole(feature);
                    }
                    else if (After(text, "FLAVOR:"u8, out var flavor))
                    {
                        // Cura for Ultimaker printers: thicker filament, or E in mm³.
                        _filamentArea = After(flavor, "UltiGCode"u8, out _) ? 1
                            : After(flavor, "Griffin"u8, out _) ? Math.PI * 2.85 * 2.85 / 4
                            : _filamentArea;
                    }

                    break;
                case 'w':
                    if (After(text, "WIDTH:"u8, out var width))
                    {
                        TrySize(width, ref _commentWidth);
                    }

                    break;
                case 'h':
                    if (After(text, "HEIGHT:"u8, out var height))
                    {
                        TrySize(height, ref _commentHeight);
                    }

                    break;
                case 'l':
                    if (After(text, "LINE_WIDTH:"u8, out var lineWidth))
                    {
                        TrySize(lineWidth, ref _commentWidth);
                    }
                    else if (After(text, "LAYER_HEIGHT:"u8, out var layerHeight))
                    {
                        TrySize(layerHeight, ref _commentHeight);
                    }
                    else if (IsLayerMarker(text))
                    {
                        MarkLayer();
                    }

                    break;
                case 'c':
                    if (After(text, "CHANGE_LAYER"u8, out var rest) && rest.IsEmpty)
                    {
                        MarkLayer();
                    }

                    break;
                case 'b':
                    if (After(text, "BEGIN_LAYER_OBJECT"u8, out _))
                    {
                        MarkLayer();
                    }

                    break;
            }
        }

        /// <summary>"LAYER:12", "LAYER_CHANGE", "layer 3, Z = 0.6" — but not "Layer height: 0.2" or "LAYER_COUNT:39".</summary>
        private static bool IsLayerMarker(ReadOnlySpan<byte> text)
        {
            if (!After(text, "LAYER"u8, out var rest) || rest.IsEmpty)
            {
                return false;
            }

            return rest[0] is (byte)':' or (byte)' '
                ? rest.Length > 1 && rest[1] is (>= (byte)'0' and <= (byte)'9') or (byte)'-'
                : After(rest, "_CHANGE"u8, out var tail) && tail.IsEmpty;
        }

        private void SetRole(ReadOnlySpan<byte> name)
        {
            Span<byte> lower = stackalloc byte[48];
            name = name.Trim(" \t"u8);
            name = name[..Math.Min(name.Length, lower.Length)];
            Ascii.ToLower(name, lower, out var length);
            _role = GcodeRoles.Parse(lower[..length]);
        }

        private static void TrySize(ReadOnlySpan<byte> text, ref float size)
        {
            var i = 0;
            SkipBlanks(text, ref i);
            if (TryNumber(text, ref i, out var value) && value is > 0.005 and < 8)
            {
                size = (float)value;
            }
        }

        /// <summary>Whether <paramref name="text"/> starts with <paramref name="prefix"/>, whatever the case, and what follows.</summary>
        private static bool After(ReadOnlySpan<byte> text, ReadOnlySpan<byte> prefix, out ReadOnlySpan<byte> rest)
        {
            if (text.Length >= prefix.Length && Ascii.EqualsIgnoreCase(text[..prefix.Length], prefix))
            {
                rest = text[prefix.Length..];
                return true;
            }

            rest = default;
            return false;
        }

        // -------------------------------------------------------------- text

        private static void SkipBlanks(ReadOnlySpan<byte> text, ref int i)
        {
            while (i < text.Length && text[i] is (byte)' ' or (byte)'\t' or (byte)'\r')
            {
                i++;
            }
        }

        /// <summary>The next letter and its number: X12.5. Ends at a comment, a checksum or the end of the line.</summary>
        private static bool NextWord(ReadOnlySpan<byte> text, ref int i, out char letter, out double value)
        {
            letter = default;
            value = 0;
            while (true)
            {
                SkipBlanks(text, ref i);
                if (i >= text.Length || text[i] is (byte)';' or (byte)'(' or (byte)'*')
                {
                    return false;
                }

                letter = (char)(text[i++] | 0x20);
                SkipBlanks(text, ref i);
                if (TryNumber(text, ref i, out value))
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// A decimal number without an exponent: in "X1.5E3" the E is the extruder's.
        /// Reads eighteen significant digits, more than any slicer writes.
        /// </summary>
        private static bool TryNumber(ReadOnlySpan<byte> text, ref int i, out double value)
        {
            var at = i;
            var negative = false;
            if (at < text.Length && text[at] is (byte)'-' or (byte)'+')
            {
                negative = text[at] == '-';
                at++;
            }

            long digits = 0;
            int count = 0, decimals = 0;
            var any = false;
            var point = false;
            for (; at < text.Length; at++)
            {
                var digit = (uint)(text[at] - '0');
                if (digit <= 9)
                {
                    any = true;
                    if (count < 18)
                    {
                        digits = (digits * 10) + digit;
                        count += digits == 0 ? 0 : 1;
                        decimals += point ? 1 : 0;
                    }
                    else if (!point)
                    {
                        value = 0;
                        return false;
                    }
                }
                else if (text[at] == '.' && !point)
                {
                    point = true;
                }
                else
                {
                    break;
                }
            }

            value = 0;
            if (!any)
            {
                return false;
            }

            i = at;
            value = digits / PowersOfTen[Math.Min(decimals, 18)];
            value = negative ? -value : value;
            return true;
        }
    }
}
