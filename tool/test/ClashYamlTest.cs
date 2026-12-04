using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace RoutingStudio
{
    internal static class ClashYamlTest
    {
        private static int checks;

        public static int Run()
        {
            checks = 0;
            ClashProfile();
            Scalars();
            BlockStrings();
            FlowCollections();
            StrictJson();
            InvalidYaml();
            Limits();
            return checks;
        }

        private static JsonObject Read(string input) => ClashYaml.Read(new StringReader(input));

        private static void Equal<T>(T expected, T actual)
        {
            if (!object.Equals(expected, actual))
                throw new Exception($"检查 {checks + 1} 失败：预期 {expected}，实际 {actual}。");
            checks++;
        }

        private static void Invalid(string input, int line, string category)
        {
            try { Read(input); }
            catch (InvalidDataException error)
            {
                Equal($"第 {line} 行：{category}。", error.Message);
                Equal<Exception>(null, error.InnerException);
                return;
            }
            throw new Exception($"检查 {checks + 1} 失败：预期拒绝 {category}。");
        }

        private static void ClashProfile()
        {
            // 公开 Clash 配置结构：HTTP/SOCKS 节点、策略组、规则提供器和 DNS。
            const string yaml = """
                mixed-port: 7890
                allow-lan: false
                proxies:
                - name: '北京 #1'
                  type: http
                  server: 192.0.2.1
                  port: 8080
                  username: demo
                  password: 'it''s # literal'
                - {name: SOCKS, type: socks5, server: '2001:db8::1', port: 1080}
                proxy-groups:
                  - name: Auto
                    type: url-test
                    proxies: ['北京 #1', SOCKS, DIRECT]
                    url: https://www.example.com/status?q=1#fragment
                    interval: 300
                rule-providers:
                  local:
                    type: inline
                    behavior: domain
                    payload:
                      - '+.example.org'
                dns:
                  enable: true
                  nameserver: [https://1.1.1.1/dns-query, 'tls://[2001:db8::1]']
                rules:
                - DOMAIN-SUFFIX,example.org,Auto # 路由说明
                - MATCH,DIRECT
                """;
            JsonObject root = Read("\uFEFF" + yaml.Replace("\n", "\r\n"));
            Equal(7890, root["mixed-port"].GetValue<int>());
            Equal(false, root["allow-lan"].GetValue<bool>());
            Equal("it's # literal", root["proxies"][0]["password"].GetValue<string>());
            Equal("2001:db8::1", root["proxies"][1]["server"].GetValue<string>());
            Equal("北京 #1", root["proxy-groups"][0]["proxies"][0].GetValue<string>());
            Equal("https://www.example.com/status?q=1#fragment", root["proxy-groups"][0]["url"].GetValue<string>());
            Equal("+.example.org", root["rule-providers"]["local"]["payload"][0].GetValue<string>());
            Equal("tls://[2001:db8::1]", root["dns"]["nameserver"][1].GetValue<string>());
            Equal("DOMAIN-SUFFIX,example.org,Auto", root["rules"][0].GetValue<string>());
            Equal("MATCH,DIRECT", root["rules"][1].GetValue<string>());
            Equal(true, JsonNode.DeepEquals(root, Read(ClashYaml.Serialize(root))));
        }

        private static void Scalars()
        {
            JsonObject root = Read("""
                "x:y": "冒号: #保留 \u4E2D \U0001F603 \x21 \\ \" \/ \n"
                quoted: '001'
                nulled: [~, null, NULL, Null]
                missing:
                truth: [true, True, TRUE, false, False, FALSE]
                text: [yes, ON, Falsey, +, 1e, 01a]
                numeric: [0012, -0002, +.5, 4., 3.2e+4, 0xFF, 0o21, 123456789012345678901234567891]
                spaced: use a # comment
                hash: a#literal
                empty: ""
                0012: original key
                continued: 'quoted
                  continuation'
                escaped: "one\
                  two"
                plain: one
                  two

                  three # 最后一行
                items:
                  -
                  - - alpha
                    - beta
                  -
                    key: item
                """);
            Equal("冒号: #保留 中 😃 ! \\ \" / \n", root["x:y"].GetValue<string>());
            Equal("001", root["quoted"].GetValue<string>());
            Equal("[null,null,null,null]", root["nulled"].ToJsonString());
            Equal(true, root.ContainsKey("missing"));
            Equal<JsonNode>(null, root["missing"]);
            Equal("[true,true,true,false,false,false]", root["truth"].ToJsonString());
            Equal("ON", root["text"][1].GetValue<string>());
            Equal("+", root["text"][3].GetValue<string>());
            Equal("[12,-2,0.5,4.0,3.2e+4,255,17,123456789012345678901234567891]", root["numeric"].ToJsonString());
            Equal("use a", root["spaced"].GetValue<string>());
            Equal("a#literal", root["hash"].GetValue<string>());
            Equal("", root["empty"].GetValue<string>());
            Equal("original key", root["0012"].GetValue<string>());
            Equal("quoted continuation", root["continued"].GetValue<string>());
            Equal("onetwo", root["escaped"].GetValue<string>());
            Equal("one two\nthree", root["plain"].GetValue<string>());
            Equal<JsonNode>(null, root["items"][0]);
            Equal("beta", root["items"][1][1].GetValue<string>());
            Equal("item", root["items"][2]["key"].GetValue<string>());
            Equal(true, Read("a: true\rb: true")["b"].GetValue<bool>());
        }

        private static void BlockStrings()
        {
            JsonObject root = Read("""
                literal: |
                  # 这不是注释
                  first: a

                  second
                folded: >-
                  one
                  two

                  three
                    more
                  four
                explicit: |+2
                   leading space

                following: 1
                missing: |
                keep: |+

                sequence:
                  - |-
                    item
                  - name: next
                    text: >2
                      a
                      b
                """);
            Equal("# 这不是注释\nfirst: a\n\nsecond\n", root["literal"].GetValue<string>());
            Equal("one two\nthree\n  more\nfour", root["folded"].GetValue<string>());
            Equal(" leading space\n\n", root["explicit"].GetValue<string>());
            Equal(1, root["following"].GetValue<int>());
            Equal("", root["missing"].GetValue<string>());
            Equal("\n", root["keep"].GetValue<string>());
            Equal("item", root["sequence"][0].GetValue<string>());
            Equal("a b", root["sequence"][1]["text"].GetValue<string>());
            Equal("no newline", Read("a: |\n  no newline")["a"].GetValue<string>());
            Equal("one\n", Read("a: |\n    one\n  # comment\nb: 2")["a"].GetValue<string>());
            Equal("\n", Read("a: |+\n      \n    ")["a"].GetValue<string>());
        }

        private static void FlowCollections()
        {
            JsonObject root = Read("""
                # YAML 可通过文档标记明确进入流式映射。
                --- {"compact":true, 'empty': , top: [
                  a, {nested: false, url: https://example.org/#site}, # 附注
                  [1, 2, 3,],
                ],}
                ... # 文档结尾
                """);
            Equal(true, root["compact"].GetValue<bool>());
            Equal<JsonNode>(null, root["empty"]);
            Equal("https://example.org/#site", root["top"][1]["url"].GetValue<string>());
            Equal(3, root["top"][2][2].GetValue<int>());
            Equal(7890, Read("{mixed-port: 7890}")["mixed-port"].GetValue<int>());
            Equal(0, Read("{}").Count);
            Equal(0, Read("---\n{}").Count);
        }

        private static void StrictJson()
        {
            JsonObject root = Read("\uFEFF{\r\n  \"config\": {\"n\": -2.5E-8, \"s\": \"\\ud83d\\ude03\"},\r\n  \"rules\": [\"MATCH,DIRECT\"],\r\n  \"empty\": null\r\n}");
            Equal("-2.5E-8", root["config"]["n"].ToJsonString());
            Equal("😃", root["config"]["s"].GetValue<string>());
            Equal<JsonNode>(null, root["empty"]);
            Equal(true, JsonNode.DeepEquals(root, Read(ClashYaml.Serialize(root))));
            Equal("\u0080\u2028", Read("{\"s\":\"\u0080\u2028\"}")["s"].GetValue<string>());
            Invalid("{\"secret\": 1,\n \"\\u0073ecret\": 2}", 2, "重复键");
            Invalid("{\"outer\": [{\"key\": 0,\n \"key\": 1}]}", 2, "重复键");
            Invalid("{\"secret\": 01}", 1, "JSON 语法");
            Invalid("{\"secret\": 1,}", 1, "JSON 语法");
            Invalid("{\"secret\": /* value */ true}", 1, "JSON 语法");
            Invalid("{\"secret\": 'string'}", 1, "JSON 语法");
            Invalid("{\"secret\": 1} {}", 1, "JSON 语法");
            Invalid("{\"secret\":", 1, "JSON 语法");
            Invalid("{\"secret\": \"\\ud800\"}", 1, "JSON 字符串编码");
        }

        private static void InvalidYaml()
        {
            Invalid("private-key: alpha\n'private-key': bravo", 2, "重复键");
            Invalid("outer:\n  - {private-key: a, 'private-key': b}", 2, "重复键");
            Invalid("a:\n  b: good\n   c: bad", 3, "非法缩进");
            Invalid("a:\n  b:\n    c: good\n   d: bad", 4, "非法缩进");
            Invalid("a:\n\tb: secret", 2, "缩进不能使用制表符");
            Invalid("a: \"first\nsecond\"", 2, "非法缩进");
            Invalid("a: &secret value", 1, "不支持标签、锚点或别名");
            Invalid("a: [*secret]", 1, "不支持标签、锚点或别名");
            Invalid("a: !secret value", 1, "不支持标签、锚点或别名");
            Invalid("a: {<<: {secret: value}}", 1, "不支持合并键");
            Invalid("a: [1,,2]", 1, "流式标量语法");
            Invalid("a: [1, 2}]", 1, "流式集合缺少分隔符");
            Invalid("a: \"secret\\q\"", 1, "无效双引号转义");
            Invalid("a: '\n  secret", 2, "引号未闭合");
            Invalid("a: |00\n  secret", 1, "块字符串头语法");
            Invalid("a: |\n    first\n  secret", 3, "块字符串缩进");
            Invalid("---\na: 1\n---\nsecret: value", 3, "不支持多个文档");
            Invalid("- secret", 1, "根节点必须是映射");
            Invalid("a: private\u0000value", 1, "禁止的控制字符");
            Invalid("a: \uD800", 1, "字符编码");
            Invalid("a: -.inf", 1, "非有限数字");
            Invalid("a: 0x10000000000000000", 1, "非十进制整数超出范围");
        }

        private static void Limits()
        {
            // 根、容器和叶值各计一个节点；键不计为节点。
            string Nest(string header, int levels, string tail) =>
                header + new string('[', levels) + "0" + new string(']', levels) + tail;
            Equal(1, Read(Nest("a: ", 62, "")).Count);
            Invalid(Nest("a: ", 63, ""), 1, "嵌套深度超过 64");
            Equal(1, Read(Nest("{\"a\":", 62, "}")).Count);
            Invalid(Nest("{\"a\":", 63, "}"), 1, "嵌套深度超过 64");

            string BlockNest(int maps)
            {
                var document = new StringBuilder();
                for (int i = 0; i < maps - 1; i++) document.Append(' ', i).Append("a:\n");
                return document.Append(' ', maps - 1).Append("a: 0").ToString();
            }
            Equal(1, Read(BlockNest(63)).Count);
            Invalid(BlockNest(64), 64, "嵌套深度超过 64");

            var block = new StringBuilder("a:\n");
            for (int i = 0; i < 99_998; i++) block.Append("- x\n");
            Equal(99_998, ((JsonArray)Read(block.ToString())["a"]).Count);
            Invalid(block.Append("- x\n").ToString(), 100_000, "节点数量超过上限");

            var json = new StringBuilder("{\"a\":[");
            for (int i = 0; i < 99_997; i++) json.Append("0,");
            Equal(99_998, ((JsonArray)Read(json.ToString() + "0]}")["a"]).Count);
            Invalid(json.Append("0,0]}").ToString(), 1, "节点数量超过上限");

            const string ending = "\na: true";
            const int bytes = 4 * 1024 * 1024;
            int available = bytes - ending.Length - 1;
            string document = "#" + new string('界', available / 3) + new string('a', available % 3) + ending;
            Equal(true, Read(document)["a"].GetValue<bool>());
            Invalid(document + " ", 1, "输入超过 4 MiB");
            Invalid(new string('a', bytes + 1), 1, "输入超过 4 MiB");
        }
    }
}
