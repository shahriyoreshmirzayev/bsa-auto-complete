// Dependencies (.NET 6 or later, standard library only, no third-party packages):
//   System.Net.Http, System.Net.Http.Headers, System.Text, System.Text.Json,
//   System.Text.Json.Nodes, System.IO, System.Globalization, System.Collections.Generic
//
// edu.bsa.uz (BSA / Argos LMS) course auto-completer + certificate fetcher.
//
// Usage:
//   dotnet run -- <courseId> [--token JWT | --token-file PATH] [--out DIR]
//
// Token = raw JWT from localStorage key "accessToken" on edu.bsa.uz.
// Idempotent: safe to re-run on already-completed courses.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

class BsaAutoComplete
{
    const string BASE = "https://edu.bsa.uz/api/LMS";

    const string Usage = "usage: bsa_auto_complete.py [-h] [--token TOKEN] [--token-file TOKEN_FILE] [--out OUT] course_id";

    static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    static async Task<(int Status, byte[] Body)> Api(string path, string method = "GET", string token = "", JsonNode? body = null, string accept = "application/json")
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), BASE + path);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        if (body != null)
        {
            byte[] data = Encoding.UTF8.GetBytes(body.ToJsonString());
            req.Content = new ByteArrayContent(data);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        else
        {
            // POST without a body -> nginx 411 Length Required without this header
            req.Content = new ByteArrayContent(Array.Empty<byte>());
        }
        // Non-2xx responses do not throw here; the status and body are returned, as urllib's HTTPError path does.
        using HttpResponseMessage r = await Http.SendAsync(req);
        byte[] bytes = await r.Content.ReadAsByteArrayAsync();
        return ((int)r.StatusCode, bytes);
    }

    static async Task<(int Status, object? Value)> Jget(string path, string token)
    {
        var (st, raw) = await Api(path, token: token);
        try
        {
            using var ms = new MemoryStream(raw);
            return (st, JsonNode.Parse(ms));
        }
        catch (Exception)
        {
            return (st, raw);
        }
    }

    static IEnumerable<(object? ModuleId, object? GpmId, object? LessonId, object? Label)> TreeLeaves(object? node, object? module = null)
    {
        if (PyEqInt(Get(node, "datatype"), 1)) module = Get(node, "key");
        object? kids = Get(node, "children");
        if (!Truthy(kids))
        {
            yield return (module, Get(node, "gpmId"), Get(node, "key"), Get(node, "label"));
            yield break;
        }
        foreach (object? c in Items(kids))
            foreach (var leaf in TreeLeaves(c, module))
                yield return leaf;
    }

    static int UsageError(string message)
    {
        Console.Error.WriteLine(Usage);
        Console.Error.WriteLine($"bsa_auto_complete.py: error: {message}");
        return 2;
    }

    static async Task<int> Main(string[] args)
    {
        string? courseIdRaw = null;
        string? token = null;
        string tokenFile = "token.txt";
        string @out = ".";

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "-h" || arg == "--help")
            {
                Console.WriteLine(Usage);
                return 0;
            }
            string name = arg;
            string? value = null;
            int eq = arg.IndexOf('=');
            if (arg.StartsWith("--") && eq > 0)
            {
                name = arg.Substring(0, eq);
                value = arg.Substring(eq + 1);
            }
            switch (name)
            {
                case "--token":
                case "--token-file":
                case "--out":
                    if (value == null)
                    {
                        if (i + 1 >= args.Length) return UsageError($"argument {name}: expected one argument");
                        value = args[++i];
                    }
                    if (name == "--token") token = value;
                    else if (name == "--token-file") tokenFile = value;
                    else @out = value;
                    break;
                default:
                    if (!arg.StartsWith("-") && courseIdRaw == null) courseIdRaw = arg;
                    else return UsageError($"unrecognized arguments: {arg}");
                    break;
            }
        }

        if (courseIdRaw == null) return UsageError("the following arguments are required: course_id");
        if (!int.TryParse(courseIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cid))
            return UsageError($"argument course_id: invalid int value: '{courseIdRaw}'");

        // a.token or open(a.token_file).read().strip()
        if (string.IsNullOrEmpty(token)) token = File.ReadAllText(tokenFile).Trim();

        // 1. course tree (learner role: only the Mobile variant returns content)
        var (st, tree) = await Jget($"/Mobile/GetCourseContentTree?courseId={cid}", token);
        object? root = Get(tree, "result");
        if (!Truthy(root))
        {
            Console.Error.WriteLine($"course tree failed: HTTP {st} {Slice(PyStr(tree), 200)}");
            return 1;
        }
        string labelText = Truthy(Get(root, "label")) ? Slice(PyStr(Get(root, "label")), 80) : "";
        Console.WriteLine($"course: {labelText} | isCertificate: {PyStr(Get(root, "isCertificate"))}");

        // 2. start course (idempotent)
        await Api($"/CourseProgress/StartCourse?courseId={cid}", "POST", token);

        // 3. mark every lesson/content item done
        int done = 0;
        foreach (var (moduleId, gpmId, lessonId, label) in TreeLeaves(root))
        {
            string q = $"courseId={cid}&moduleId={PyStr(moduleId)}&gpmId={PyStr(gpmId)}";
            await Api($"/CourseProgress/StartGeneralTask?{q}", "POST", token);
            await Api($"/CourseProgress/FinishGeneralTask?{q}", "POST", token);
            done++;
        }
        Console.WriteLine($"lessons finished: {done}");

        var (_, prog) = await Jget($"/CourseProgress/UserCourseProgress?courseId={cid}", token);
        Console.WriteLine($"progress: {PyStr(prog)}");

        // 4. final quiz (if the course has one)
        var (_, quizzes) = await Jget($"/StudyProgramExam/GetCourseQuizList?courseId={cid}", token);
        object? quizId = null;
        if (quizzes is JsonArray quizArr && quizArr.Count > 0) quizId = Get(quizArr[0], "id");
        if (Truthy(quizId))
        {
            await SolveQuiz(cid, token, quizId);
        }
        else
        {
            Console.WriteLine("no final quiz for this course");
        }

        // 5. certificate
        byte[] pdf;
        (st, pdf) = await Api($"/Certificate/CreateOrGetCertificate?courseId={cid}", "POST", token, null, "application/octet-stream");
        if (st == 200 && IsPdf(pdf))
        {
            string outPath = Path.Combine(@out, $"sertifikat_{cid}.pdf");
            File.WriteAllBytes(outPath, pdf);
            Console.WriteLine($"certificate saved: {outPath} {pdf.Length} bytes");
        }
        else
        {
            Console.WriteLine($"certificate not issued yet: HTTP {st} {Preview(pdf, 200)}");
        }

        // 6. verify record
        var (_, certs) = await Jget("/Certificate/GetCertificatesByUserId", token);
        foreach (object? c in Items(certs))
        {
            if (PyEqInt(Get(c, "courseId"), cid))
            {
                Console.WriteLine($"cert: {PyStr(Get(c, "certificateSeria"))} {PyStr(Get(c, "certificateNumber"))} given: {PyStr(Get(c, "givenTime"))} active: {PyStr(Get(c, "certificateActive"))}");
                Console.WriteLine("verify: https://edu.bsa.uz/certificate/" + PyStr(Get(c, "id")));
            }
        }
        return 0;
    }

    // Step 4 body from main(), moved into a helper method with the same order of operations.
    static async Task SolveQuiz(int cid, string token, object? quizId)
    {
        var (_, qdata) = await Jget($"/Mobile/GetAllQuestionsByQuizId?courseId={cid}&quizId={PyStr(quizId)}", token);
        var (_, variant) = await Jget($"/QuizLevelQuestion/GetAllQuestionsByQuizId?courseId={cid}&quizId={PyStr(quizId)}", token);
        object? variantId = Get(variant, "item2");
        var questions = new List<object?>();
        foreach (object? lvl in Items(Get(qdata, "result")))
            foreach (object? cat in Items(Get(lvl, "quizQuestionCategories")))
                foreach (object? qq in Items(Get(cat, "quizQuestions")))
                    questions.Add(Get(qq, "id"));

        var quizQuestions = new JsonArray();
        var payload = new JsonObject
        {
            ["quizId"] = Clone(quizId),
            ["quizQuestions"] = quizQuestions,
        };
        foreach (object? qid in questions)
        {
            var (_, q) = await Jget($"/QuizQuestion/GetQuestionById?questionId={PyStr(qid)}", token);
            var answers = new JsonArray();
            foreach (object? ans in Items(Get(q, "quizQuestionAnswers")))
            {
                answers.Add(new JsonObject
                {
                    ["answerId"] = Clone(Get(ans, "id")),
                    ["state"] = Truthy(Get(ans, "isRight")),
                    ["answerMatchId"] = Clone(Get(ans, "answerMatchId")),
                });
            }
            quizQuestions.Add(new JsonObject
            {
                ["quizQuestionId"] = Clone(qid),
                ["answers"] = answers,
            });
        }

        var (stSave, rawSave) = await Api($"/QuizResult/QuizResultSaveJson?variantId={PyStr(variantId)}", "POST", token, payload);
        Console.WriteLine($"save answers: {stSave} {Preview(rawSave, 60)}");
        var (stCheck, rawCheck) = await Api($"/QuizResult/CheckQuizSolvedByUser?quizId={PyStr(quizId)}&courseId={cid}&variantId={PyStr(variantId)}", "POST", token);
        Console.WriteLine($"check solved: {stCheck} {Preview(rawCheck, 60)}");
        var (_, res) = await Jget($"/QuizResult/GetQuizDataQuizResults?quizId={PyStr(quizId)}", token);
        Console.WriteLine($"isPassed: {PyStr(Get(res, "isPassed"))} | results: {PyStr(Get(res, "quizResults"))}");
    }

    // ---- Helpers emulating the Python dynamic-value behaviour ----

    // dict.get(key): value for a JSON object member, otherwise null (None)
    static object? Get(object? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out JsonNode? value) ? value : null;

    // iteration for "x or []" over a JSON array
    static IEnumerable<object?> Items(object? v) =>
        v is JsonArray a ? (IEnumerable<object?>)a : Array.Empty<object?>();

    // Python truthiness
    static bool Truthy(object? v)
    {
        switch (v)
        {
            case null:
                return false;
            case byte[] b:
                return b.Length > 0;
            case JsonArray a:
                return a.Count > 0;
            case JsonObject o:
                return o.Count > 0;
            case JsonValue jv:
                {
                    JsonElement el = jv.GetValue<JsonElement>();
                    switch (el.ValueKind)
                    {
                        case JsonValueKind.String: return el.GetString()!.Length > 0;
                        case JsonValueKind.True: return true;
                        case JsonValueKind.False: return false;
                        case JsonValueKind.Number: return el.GetDouble() != 0;
                        default: return true;
                    }
                }
            default:
                return true;
        }
    }

    // Python "==" against an int (True == 1, False == 0, 1.0 == 1)
    static bool PyEqInt(object? v, long n)
    {
        if (v is JsonValue jv)
        {
            JsonElement el = jv.GetValue<JsonElement>();
            switch (el.ValueKind)
            {
                case JsonValueKind.Number: return el.TryGetDouble(out double d) && d == n;
                case JsonValueKind.True: return n == 1;
                case JsonValueKind.False: return n == 0;
            }
        }
        return false;
    }

    // Python str() / f-string formatting of a value
    static string PyStr(object? v)
    {
        switch (v)
        {
            case null:
                return "None";
            case byte[] b:
                return Encoding.UTF8.GetString(b);
            case JsonValue jv:
                {
                    JsonElement el = jv.GetValue<JsonElement>();
                    switch (el.ValueKind)
                    {
                        case JsonValueKind.String: return el.GetString()!;
                        case JsonValueKind.True: return "True";
                        case JsonValueKind.False: return "False";
                        default: return el.GetRawText();
                    }
                }
            case JsonNode n:
                return n.ToJsonString();
            default:
                return v.ToString() ?? "";
        }
    }

    // json value copy for embedding in a new payload (JsonNode can only have one parent)
    static JsonNode? Clone(object? v) => v is JsonNode n ? n.DeepClone() : null;

    // Python str slicing [:n]
    static string Slice(string s, int n) => s.Length <= n ? s : s.Substring(0, n);

    // Python bytes slicing [:n] printed as text
    static string Preview(byte[] b, int n) => Encoding.UTF8.GetString(b, 0, Math.Min(n, b.Length));

    // pdf[:4] == b"%PDF"
    static bool IsPdf(byte[] b) =>
        b.Length >= 4 && b[0] == 0x25 && b[1] == 0x50 && b[2] == 0x44 && b[3] == 0x46;
}
