using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoutingStudio
{
    internal static class ClashYaml
    {
        private const int MaxInputBytes = 4 * 1024 * 1024;
        private const int MaxDepth = 64;
        private const int MaxNodes = 100_000;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static JsonObject Read(TextReader reader)
        {
            var source = new StringBuilder();
            var buffer = new char[8192];
            string input;
            try
            {
                int read;
                while ((read = reader.Read(buffer, 0, Math.Min(buffer.Length, MaxInputBytes - source.Length + 1))) != 0)
                {
                    if (source.Length + read > MaxInputBytes)
                        throw Error(1, "输入超过 4 MiB");
                    source.Append(buffer, 0, read);
                }
                input = source.ToString();
                // TextReader 不暴露原始字节数，统一按 UTF-8 计算输入上限。
                if (Utf8.GetByteCount(input) > MaxInputBytes)
                    throw Error(1, "输入超过 4 MiB");
            }
            catch (Exception error) when (error is DecoderFallbackException or EncoderFallbackException)
            {
                throw Error(1, "字符编码");
            }

            if (input.Length > 0 && input[0] == '\uFEFF')
                input = input.Substring(1);
            input = input.Replace("\r\n", "\n").Replace('\r', '\n');
            ReadOnlySpan<char> start = input.AsSpan().TrimStart(" \t\n");
            if (!start.IsEmpty && start[0] == '{')
            {
                ReadOnlySpan<char> key = start.Slice(1).TrimStart(" \t\n");
                // 双引号首键按严格 JSON 解析；用 --- 可明确选择 YAML 流式映射。
                if (key.IsEmpty || key[0] is '"' or '}')
                    return ReadJson(Utf8.GetBytes(input));
            }
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if ((c < ' ' && c is not ('\t' or '\n')) ||
                    (c is >= '\u007F' and <= '\u009F' && c != '\u0085') ||
                    c is '\uFFFE' or '\uFFFF')
                    throw Error(input.AsSpan(0, i).Count('\n') + 1, "禁止的控制字符");
            }
            return new YamlReader(input).ReadDocument();
        }

        internal static string Serialize(JsonObject value) => value.ToJsonString();

        private static InvalidDataException Error(long line, string category) =>
            new InvalidDataException(FormattableString.Invariant($"第 {line} 行：{category}。"));

        private static JsonObject ReadJson(byte[] input)
        {
            var reader = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = MaxDepth + 1 });
            int remaining = MaxNodes;
            try
            {
                reader.Read();
                var root = (JsonObject)ReadJsonNode(input, ref reader, 1, ref remaining);
                if (reader.Read())
                    throw Error(JsonLine(input, reader), "JSON 语法");
                return root;
            }
            catch (JsonException error)
            {
                throw Error(error.LineNumber.GetValueOrDefault() + 1, "JSON 语法");
            }
        }

        private static int JsonLine(ReadOnlySpan<byte> input, Utf8JsonReader reader) =>
            input.Slice(0, (int)reader.TokenStartIndex).Count((byte)'\n') + 1;

        private static string ReadJsonString(ReadOnlySpan<byte> input, Utf8JsonReader reader)
        {
            try { return reader.GetString(); }
            catch (InvalidOperationException) { throw Error(JsonLine(input, reader), "JSON 字符串编码"); }
        }

        private static JsonNode ReadJsonNode(ReadOnlySpan<byte> input, ref Utf8JsonReader reader, int depth, ref int remaining)
        {
            if (depth > MaxDepth)
                throw Error(JsonLine(input, reader), "嵌套深度超过 64");
            if (--remaining < 0)
                throw Error(JsonLine(input, reader), "节点数量超过上限");
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    var map = new JsonObject();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        string key = ReadJsonString(input, reader);
                        if (map.ContainsKey(key))
                            throw Error(JsonLine(input, reader), "重复键");
                        reader.Read();
                        map.Add(key, ReadJsonNode(input, ref reader, depth + 1, ref remaining));
                    }
                    return map;
                case JsonTokenType.StartArray:
                    var array = new JsonArray();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        array.Add(ReadJsonNode(input, ref reader, depth + 1, ref remaining));
                    return array;
                case JsonTokenType.String: return JsonValue.Create(ReadJsonString(input, reader));
                case JsonTokenType.Number: return JsonNode.Parse(reader.ValueSpan);
                case JsonTokenType.True: return JsonValue.Create(true);
                case JsonTokenType.False: return JsonValue.Create(false);
                case JsonTokenType.Null: return null;
                default: throw Error(JsonLine(input, reader), "JSON 语法");
            }
        }

        private static bool Horizontal(char c) => c is ' ' or '\t';
        private static bool Separation(char c) => Horizontal(c) || c == '\n';
        private static bool FlowPunctuation(char c) => c is ',' or '[' or ']' or '{' or '}';
        private static bool Digit(char c) => c is >= '0' and <= '9';
        private static int Hex(char c) =>
            Digit(c) ? c - '0' : (c | 32) is >= 'a' and <= 'f' ? (c | 32) - 'a' + 10 : -1;

        private sealed class YamlReader
        {
            private readonly string source;
            private int position;
            private int lineStart;
            private int line = 1;
            private int remaining = MaxNodes;

            internal YamlReader(string source) { this.source = source; }

            private bool End => position == source.Length;
            private char Current => At(position);
            private char At(int i) => i < source.Length ? source[i] : '\0';
            private bool LineEnd => End || Current == '\n';
            private InvalidDataException Fail(string category) => Error(line, category);

            internal JsonObject ReadDocument()
            {
                SkipBlankLines();
                if (Marker("---"))
                {
                    position += 3;
                    SkipHorizontal();
                    if (LineEnd || Current == '#')
                    {
                        FinishLine();
                        SkipBlankLines();
                    }
                    else if (Current != '{')
                        throw Fail("文档起始标记");
                }

                if (End || Marker("..."))
                    throw Fail("根节点必须是映射");
                MoveToContent();
                int rootLine = line;
                JsonNode root = ReadBlock(1, position - lineStart);
                SkipBlankLines();
                if (Marker("..."))
                {
                    position += 3;
                    FinishLine();
                    SkipBlankLines();
                }
                if (!End)
                    throw Fail(Marker("---") ? "不支持多个文档" : "缩进或额外内容");
                return root as JsonObject ?? throw Error(rootLine, "根节点必须是映射");
            }

            private void CountNode(int depth, int nodeLine)
            {
                if (depth > MaxDepth)
                    throw Error(nodeLine, "嵌套深度超过 64");
                if (--remaining < 0)
                    throw Error(nodeLine, "节点数量超过上限");
            }

            private int AfterSpaces(int i)
            {
                while (At(i) == ' ') i++;
                return i;
            }

            private int AfterHorizontal(int i)
            {
                while (Horizontal(At(i))) i++;
                return i;
            }

            private void SkipHorizontal() => position = AfterHorizontal(position);

            private int LineBoundary(int i)
            {
                int end = source.IndexOf('\n', i);
                return end < 0 ? source.Length : end;
            }

            private void NextLine()
            {
                position = LineBoundary(position);
                if (!End)
                {
                    position++;
                    line++;
                }
                lineStart = position;
            }

            private void SkipBlankLines()
            {
                while (!End)
                {
                    int i = AfterHorizontal(position);
                    if (i == source.Length || At(i) is '#' or '\n')
                        NextLine();
                    else
                        break;
                }
            }

            private void MoveToContent()
            {
                position = AfterSpaces(position);
                if (Current == '\t')
                    throw Fail("缩进不能使用制表符");
            }

            private bool Marker(string marker) =>
                position == lineStart && source.AsSpan(position).StartsWith(marker, StringComparison.Ordinal) &&
                (position + marker.Length == source.Length || Separation(At(position + marker.Length)));

            private bool IsComment(int i) =>
                At(i) == '#' && (i == 0 || Separation(At(i - 1)));

            private bool Dash(int i) => At(i) == '-' && (i + 1 == source.Length || Separation(At(i + 1)));

            private void FinishLine()
            {
                SkipHorizontal();
                if (!LineEnd && !IsComment(position))
                    throw Fail("行尾语法");
                NextLine();
            }

            private int NextIndent()
            {
                SkipBlankLines();
                if (End || Marker("---") || Marker("..."))
                    return -1;
                int next = AfterSpaces(position);
                if (At(next) == '\t')
                    throw Fail("缩进不能使用制表符");
                return next - lineStart;
            }

            private JsonNode ReadBlock(int depth, int indent)
            {
                if (Dash(position))
                    return ReadBlockSequence(depth, indent);
                int colon = BlockColon();
                if (colon >= 0)
                    return ReadBlockMap(depth, indent, colon);
                return ReadBlockValue(depth, indent - 1, false);
            }

            private JsonArray ReadBlockSequence(int depth, int indent)
            {
                CountNode(depth, line);
                var array = new JsonArray();
                while (true)
                {
                    position++;
                    SkipHorizontal();
                    int column = position - lineStart;
                    int colon = BlockColon();
                    JsonNode item = Dash(position) ? ReadBlockSequence(depth + 1, column) :
                        colon >= 0 ? ReadBlockMap(depth + 1, column, colon) :
                        ReadBlockValue(depth + 1, indent, false);
                    array.Add(item);
                    int next = NextIndent();
                    if (next > indent)
                        throw Fail("非法缩进");
                    if (next != indent || !Dash(lineStart + indent))
                        return array;
                    position = lineStart + indent;
                }
            }

            private JsonObject ReadBlockMap(int depth, int indent, int colon)
            {
                CountNode(depth, line);
                var map = new JsonObject();
                while (true)
                {
                    int keyLine = line;
                    string key = ReadBlockKey(colon);
                    CheckKey(map, key, keyLine);
                    position = colon + 1;
                    map.Add(key, ReadBlockValue(depth + 1, indent, true));
                    int next = NextIndent();
                    if (next > indent)
                        throw Fail("非法缩进");
                    if (next != indent)
                        return map;
                    position = lineStart + indent;
                    colon = BlockColon();
                    if (colon < 0 || Dash(position))
                        throw Fail("期望映射项");
                }
            }

            private int BlockColon()
            {
                char first = Current;
                if (first is '[' or '{' or '|' or '>' or '#' or '\n')
                    return -1;
                if (first is '\'' or '"')
                {
                    for (int i = position + 1; i < source.Length && At(i) != '\n'; i++)
                    {
                        if (first == '"' && At(i) == '\\')
                            i++;
                        else if (At(i) == first)
                        {
                            if (first == '\'' && At(i + 1) == '\'')
                                i++;
                            else
                            {
                                i = AfterHorizontal(i + 1);
                                return BlockSeparator(i) ? i : -1;
                            }
                        }
                    }
                    return -1;
                }
                for (int i = position; i < source.Length && At(i) != '\n'; i++)
                {
                    if (IsComment(i)) break;
                    if (BlockSeparator(i)) return i;
                }
                return -1;
            }

            private bool BlockSeparator(int i) =>
                At(i) == ':' && (i + 1 == source.Length || Separation(At(i + 1)));

            private string ReadBlockKey(int colon)
            {
                if (Current is '\'' or '"')
                    return ReadQuoted();
                CheckPlainStart();
                string key = PlainText(position, colon);
                if (key == "<<")
                    throw Fail("不支持合并键");
                return key;
            }

            private void CheckKey(JsonObject map, string key, int keyLine)
            {
                if (map.ContainsKey(key))
                    throw Error(keyLine, "重复键");
            }

            private JsonNode ReadBlockValue(int depth, int parent, bool indentlessSequence)
            {
                SkipHorizontal();
                int header = line;
                if (LineEnd || IsComment(position))
                {
                    FinishLine();
                    int next = NextIndent();
                    if (next > parent || (next == parent && indentlessSequence && Dash(lineStart + next)))
                    {
                        position = lineStart + next;
                        return ReadBlock(depth, next);
                    }
                    CountNode(depth, header);
                    return null;
                }

                CountNode(depth, header);
                if (Current is '|' or '>')
                    return JsonValue.Create(ReadLiteral(parent));

                JsonNode value;
                if (Current is '{' or '[')
                    value = ReadFlowCollection(depth);
                else if (Current is '\'' or '"')
                    value = JsonValue.Create(ReadQuoted(parent + 1));
                else
                    return ResolvePlain(ReadBlockPlain(parent), header);
                FinishLine();
                return value;
            }

            private string ReadBlockPlain(int parent)
            {
                CheckPlainStart();
                string first = ReadPlainLine("块标量中的映射分隔符");
                StringBuilder continued = null;
                while (!IsComment(position) && !End)
                {
                    NextLine();
                    int probe = position;
                    int breaks = 1;
                    while (At(AfterHorizontal(probe)) == '\n')
                    {
                        probe = LineBoundary(probe) + 1;
                        breaks++;
                    }
                    int content = AfterSpaces(probe);
                    if (content - probe <= parent || content == source.Length ||
                        At(content) is '#' or '\t' || Dash(content))
                        return continued?.ToString() ?? first;

                    line += breaks - 1;
                    lineStart = probe;
                    position = content;
                    string part = ReadPlainLine("非法缩进");
                    continued ??= new StringBuilder(first);
                    if (breaks == 1) continued.Append(' ');
                    else continued.Append('\n', breaks - 1);
                    continued.Append(part);
                }
                FinishLine();
                return continued?.ToString() ?? first;
            }

            private string ReadPlainLine(string colonError)
            {
                int start = position;
                while (!LineEnd && !IsComment(position))
                {
                    if (BlockSeparator(position))
                        throw Fail(colonError);
                    position++;
                }
                return PlainText(start, position);
            }

            private void CheckPlainStart()
            {
                if (Current is '!' or '&' or '*')
                    throw Fail("不支持标签、锚点或别名");
                if (Current is '%' or '@' or (char)96 or ',' or ']' or '}' ||
                    ((Current is ':' or '?' or '-') &&
                    (position + 1 == source.Length || Separation(At(position + 1)) || FlowPunctuation(At(position + 1)))))
                    throw Fail("不支持的 YAML 标记");
            }

            private string PlainText(int start, int end)
            {
                while (end > start && Horizontal(At(end - 1))) end--;
                return source.Substring(start, end - start);
            }

            private void SkipFlowTrivia()
            {
                while (true)
                {
                    SkipHorizontal();
                    if (Current == '\n' || IsComment(position))
                        NextLine();
                    else
                        return;
                }
            }

            private JsonNode ReadFlowCollection(int depth)
            {
                bool mapping = Current == '{';
                char close = mapping ? '}' : ']';
                position++;
                var map = mapping ? new JsonObject() : null;
                var array = mapping ? null : new JsonArray();
                while (true)
                {
                    SkipFlowTrivia();
                    if (Current == close)
                    {
                        position++;
                        return mapping ? (JsonNode)map : array;
                    }

                    int keyLine = line;
                    string key = null;
                    if (mapping)
                    {
                        bool quoted = Current is '\'' or '"';
                        key = ReadFlowScalar(true);
                        SkipFlowTrivia();
                        if (Current != ':' || (!quoted && !FlowSeparator(position)))
                            throw Fail("流式映射缺少分隔符");
                        if (!quoted && key == "<<")
                            throw Fail("不支持合并键");
                        CheckKey(map, key, keyLine);
                        position++;
                        SkipFlowTrivia();
                    }

                    int valueLine = line;
                    CountNode(depth + 1, valueLine);
                    JsonNode node;
                    if (mapping && Current is ',' or '}')
                        node = null;
                    else if (Current is '[' or '{')
                        node = ReadFlowCollection(depth + 1);
                    else
                    {
                        bool quoted = Current is '\'' or '"';
                        string value = ReadFlowScalar(false);
                        node = quoted ? JsonValue.Create(value) : ResolvePlain(value, valueLine);
                    }

                    if (mapping) map.Add(key, node);
                    else array.Add(node);

                    SkipFlowTrivia();
                    if (Current != close && Current != ',')
                        throw Fail("流式集合缺少分隔符");
                    if (Current == ',') position++;
                }
            }

            private bool FlowSeparator(int i) =>
                At(i) == ':' && (i + 1 == source.Length || Separation(At(i + 1)) || FlowPunctuation(At(i + 1)));

            private string ReadFlowScalar(bool key)
            {
                if (Current is '\'' or '"')
                    return ReadQuoted();
                if (End || Current == '\n' || FlowPunctuation(Current) || IsComment(position))
                    throw Fail("流式标量语法");
                CheckPlainStart();
                int start = position;
                while (!LineEnd && !FlowPunctuation(Current) && !IsComment(position) && !FlowSeparator(position))
                    position++;
                if (position == start || (!key && FlowSeparator(position)))
                    throw Fail("流式标量语法");
                return PlainText(start, position);
            }

            private string ReadQuoted(int minIndent = 0)
            {
                char quote = Current;
                position++;
                var result = new StringBuilder();
                int segment = position;
                while (!End)
                {
                    char c = Current;
                    if (c == quote)
                    {
                        result.Append(source, segment, position - segment);
                        position++;
                        if (quote != '\'' || Current != '\'')
                            return result.ToString();
                        result.Append('\'');
                        position++;
                        segment = position;
                    }
                    else if (c == '\n')
                    {
                        int end = position;
                        while (end > segment && Horizontal(At(end - 1))) end--;
                        result.Append(source, segment, end - segment);
                        FoldQuotedBreak(result, false, minIndent);
                        segment = position;
                    }
                    else if (quote == '"' && c == '\\')
                    {
                        result.Append(source, segment, position - segment);
                        position++;
                        if (Current == '\n')
                            FoldQuotedBreak(result, true, minIndent);
                        else
                            ReadEscape(result);
                        segment = position;
                    }
                    else
                        position++;
                }
                throw Fail("引号未闭合");
            }

            private void FoldQuotedBreak(StringBuilder result, bool escaped, int minIndent)
            {
                int breaks = 0;
                do
                {
                    if ((At(position + 1) == '-' || At(position + 1) == '.') &&
                        (source.AsSpan(position + 1).StartsWith("---", StringComparison.Ordinal) ||
                         source.AsSpan(position + 1).StartsWith("...", StringComparison.Ordinal)) &&
                        (position + 4 == source.Length || Separation(At(position + 4))))
                        throw Fail("引号未闭合");
                    NextLine();
                    SkipHorizontal();
                    breaks++;
                } while (Current == '\n');
                if (!End && AfterSpaces(lineStart) - lineStart < minIndent)
                    throw Fail("非法缩进");
                if (breaks > 1) result.Append('\n', breaks - 1);
                else if (!escaped) result.Append(' ');
            }

            private void ReadEscape(StringBuilder result)
            {
                if (End)
                    throw Fail("引号未闭合");
                char c = Current;
                position++;
                int digits = c switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
                if (digits != 0)
                {
                    uint code = 0;
                    for (int i = 0; i < digits; i++)
                    {
                        int hex = Hex(Current);
                        if (hex < 0) throw Fail("无效 Unicode 转义");
                        code = (code << 4) | (uint)hex;
                        position++;
                    }
                    if (code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                        throw Fail("无效 Unicode 转义");
                    result.Append(char.ConvertFromUtf32((int)code));
                    return;
                }
                result.Append(c switch
                {
                    '0' => '\0', 'a' => '\a', 'b' => '\b', 't' or '\t' => '\t', 'n' => '\n',
                    'v' => '\v', 'f' => '\f', 'r' => '\r', 'e' => '\u001B', 'N' => '\u0085',
                    '_' => '\u00A0', 'L' => '\u2028', 'P' => '\u2029',
                    ' ' or '"' or '/' or '\\' => c,
                    _ => throw Fail("无效双引号转义")
                });
            }

            private string ReadLiteral(int parent)
            {
                bool folded = Current == '>';
                position++;
                char chomp = '\0';
                int indent = 0;
                while (!LineEnd && !Horizontal(Current))
                {
                    if (Current is '-' or '+' && chomp == '\0') chomp = Current;
                    else if (Current is >= '1' and <= '9' && indent == 0) indent = Current - '0';
                    else throw Fail("块字符串头语法");
                    position++;
                }
                FinishLine();

                if (indent == 0)
                {
                    int probe = position;
                    int widestBlank = 0;
                    int probeLine = line;
                    int widestLine = line;
                    while (probe < source.Length)
                    {
                        int after = AfterSpaces(probe);
                        if (after == source.Length)
                        {
                            widestBlank = Math.Max(widestBlank, after - probe);
                            break;
                        }
                        if (At(after) != '\n')
                        {
                            if (after - probe > parent)
                            {
                                indent = after - probe;
                                if (widestBlank > indent)
                                    throw Error(widestLine, "块字符串缩进");
                            }
                            break;
                        }
                        if (after - probe > widestBlank)
                        {
                            widestBlank = after - probe;
                            widestLine = probeLine;
                        }
                        probe = after + 1;
                        probeLine++;
                    }
                    if (indent == 0) indent = Math.Max(parent + 1, widestBlank);
                }
                else indent += parent;

                var result = new StringBuilder();
                int breaks = 0;
                bool hasText = false, previousMore = false;
                while (!End)
                {
                    int first = AfterSpaces(position);
                    int spaces = first - position;
                    bool blank = first == source.Length || At(first) == '\n';
                    if (!blank && spaces < indent)
                    {
                        if (spaces > parent && At(first) != '#')
                            throw Fail("块字符串缩进");
                        break;
                    }

                    int end = LineBoundary(first);
                    int content = Math.Min(position + indent, end);
                    if (content < end)
                    {
                        bool more = Horizontal(At(content));
                        if (folded && hasText && !previousMore && !more)
                        {
                            if (breaks == 1) result.Append(' ');
                            else result.Append('\n', breaks - 1);
                        }
                        else result.Append('\n', breaks);
                        result.Append(source, content, end - content);
                        previousMore = more;
                        hasText = true;
                        breaks = 0;
                    }
                    if (end < source.Length) breaks++;
                    position = end;
                    NextLine();
                }
                if (chomp == '+') result.Append('\n', breaks);
                else if (chomp != '-' && hasText && breaks > 0) result.Append('\n');
                return result.ToString();
            }
        }

        private static JsonNode ResolvePlain(string value, int line)
        {
            switch (value)
            {
                case "~": case "null": case "Null": case "NULL": return null;
                case "true": case "True": case "TRUE": return JsonValue.Create(true);
                case "false": case "False": case "FALSE": return JsonValue.Create(false);
            }

            ReadOnlySpan<char> unsigned = value.AsSpan();
            bool negative = unsigned[0] == '-';
            bool signed = negative || unsigned[0] == '+';
            if (signed) unsigned = unsigned.Slice(1);
            if (unsigned.SequenceEqual(".inf") || unsigned.SequenceEqual(".Inf") || unsigned.SequenceEqual(".INF") ||
                (!signed && value is ".nan" or ".NaN" or ".NAN"))
                throw Error(line, "非有限数字");

            if (!signed && unsigned.Length > 2 && unsigned[0] == '0' && unsigned[1] is 'x' or 'o')
            {
                uint radix = unsigned[1] == 'x' ? 16u : 8u;
                ulong number = 0;
                bool overflow = false;
                foreach (char c in unsigned.Slice(2))
                {
                    int digit = Hex(c);
                    if (digit < 0 || digit >= radix)
                        return JsonValue.Create(value);
                    if (number > (ulong.MaxValue - (uint)digit) / radix) overflow = true;
                    if (!overflow) number = number * radix + (uint)digit;
                }
                if (overflow) throw Error(line, "非十进制整数超出范围");
                return JsonNode.Parse(number.ToString(CultureInfo.InvariantCulture));
            }

            int i = 0;
            while (i < unsigned.Length && Digit(unsigned[i])) i++;
            int whole = i;
            bool dot = i < unsigned.Length && unsigned[i] == '.';
            if (dot)
            {
                i++;
                while (i < unsigned.Length && Digit(unsigned[i])) i++;
            }
            int fractionEnd = i;
            if (whole == 0 && fractionEnd <= 1)
                return JsonValue.Create(value);
            if (i < unsigned.Length && unsigned[i] is 'e' or 'E')
            {
                i++;
                if (i < unsigned.Length && unsigned[i] is '+' or '-') i++;
                int exponent = i;
                while (i < unsigned.Length && Digit(unsigned[i])) i++;
                if (exponent == i) return JsonValue.Create(value);
            }
            if (i != unsigned.Length)
                return JsonValue.Create(value);

            int first = 0;
            while (first + 1 < whole && unsigned[first] == '0') first++;
            // 使用 JSON 数字文本保留精度，避免经 double 转换规则参数。
            if ((!signed || negative) && first == 0 && whole > 0 && (!dot || fractionEnd > whole + 1))
                return JsonNode.Parse(value);
            var normalized = new StringBuilder(value.Length + 2);
            if (negative) normalized.Append('-');
            if (whole == 0) normalized.Append('0');
            else normalized.Append(unsigned.Slice(first, whole - first));
            normalized.Append(unsigned.Slice(whole, fractionEnd - whole));
            if (dot && fractionEnd == whole + 1) normalized.Append('0');
            normalized.Append(unsigned.Slice(fractionEnd));
            return JsonNode.Parse(normalized.ToString());
        }
    }
}
