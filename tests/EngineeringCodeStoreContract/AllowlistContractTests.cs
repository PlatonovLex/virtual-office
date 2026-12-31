using System;
using System.Runtime.CompilerServices;
using VirtualOffice.Api;

internal static class AllowlistContractTests
{
    // Стив согласовал закрепление действующих правил публикации без расширения прав.
    // Допускаются 1–4 относительных ASCII-пути без дублей без учёта регистра.
    // Корни и расширения из матрицы ниже проверяются с учётом регистра. Регистр
    // остальной части имени свободный. Разделитель — '/', пределы — 240 символов
    // на путь и 100 на сегмент. Запрещены абсолютные пути, сегменты '.' и '..',
    // зарезервированные имена Windows и каталоги data и bin.
    // Для расширения разработчик обосновывает путь и риски, Стив явно согласует
    // изменение. Требуются отдельный PR с правкой валидатора и тестами,
    // независимое ревью, QA Луиса, приёмка команды и CI в защищённой main.
    [ModuleInitializer]
    internal static void Verify()
    {
        string[] roots = ["backend", "frontend", "tests"];
        string[] extensions = ["cs", "js", "mjs", "css", "html", "py"];

        foreach (var root in roots)
        foreach (var extension in extensions)
        {
            Expect(true, $"allow {root} / {extension}", [$"{root}/Feature/Example.{extension}"]);
            Expect(false, $"extension case {root} / {extension}",
                [$"{root}/Feature/Example.{extension.ToUpperInvariant()}"]);
        }

        string[] distinctPaths =
        [
            "backend/Feature.cs",
            "frontend/Feature.js",
            "frontend/Theme.css",
            "tests/Feature.mjs",
            "tests/Check.py"
        ];
        for (var count = 1; count <= 4; count++)
            Expect(true, $"path count {count}", distinctPaths[..count]);

        Expect(false, "null list", null);
        Expect(false, "empty list", []);
        Expect(false, "five paths", distinctPaths);
        Expect(false, "identical duplicate", ["backend/Feature.cs", "backend/Feature.cs"]);
        Expect(false, "case-insensitive duplicate", ["backend/Feature.cs", "backend/feature.cs"]);
        Expect(false, "empty path", [""]);
        Expect(false, "documentation root", ["docs/Example.cs"]);
        Expect(false, "other root", ["scripts/Example.py"]);
        Expect(false, "root prefix without boundary", ["backendExtra/Example.cs"]);
        Expect(false, "missing root", ["Example.cs"]);
        Expect(false, "other extension", ["backend/Example.txt"]);
        Expect(false, "missing extension", ["backend/Example"]);

        foreach (var root in roots)
            Expect(false, $"root case {root}", [$"{root.ToUpperInvariant()}/Example.cs"]);

        Expect(false, "parent segment", ["backend/Feature/../Example.cs"]);
        Expect(false, "current segment", ["backend/./Example.cs"]);
        Expect(false, "leading current segment", ["./backend/Example.cs"]);
        Expect(false, "rooted path", ["/backend/Example.cs"]);
        Expect(false, "drive path", ["C:/backend/Example.cs"]);
        Expect(false, "network path", ["//server/share/backend/Example.cs"]);
        Expect(false, "backslash separator", ["backend\\Example.cs"]);
        Expect(false, "empty segment", ["backend//Example.cs"]);
        Expect(false, "non-ASCII character", ["frontend/Пример.js"]);

        string[] reservedNames = ["CON", "PRN", "AUX", "NUL", "COM1", "LPT1"];
        foreach (var name in reservedNames)
            Expect(false, "Windows device filename", [$"backend/{name}.cs"]);
        Expect(false, "mixed-case Windows device segment", ["backend/NuL/Example.cs"]);
        Expect(false, "data directory", ["backend/data/Example.cs"]);
        Expect(false, "nested bin directory", ["tests/Feature/bin/Example.cs"]);

        var segment100 = new string('a', 100);
        Expect(true, "directory segment at 100 characters", [$"backend/{segment100}/Example.cs"]);
        Expect(false, "directory segment at 101 characters", [$"backend/{segment100}a/Example.cs"]);
        Expect(true, "filename at 100 characters including extension", [$"backend/{new string('b', 97)}.cs"]);
        Expect(false, "filename at 101 characters including extension", [$"backend/{new string('b', 98)}.cs"]);

        var prefix = $"backend/{segment100}/{new string('b', 100)}/";
        Expect(true, "path at 240 characters", [$"{prefix}{new string('c', 27)}.cs"]);
        Expect(false, "path at 241 characters with valid segment lengths", [$"{prefix}{new string('c', 28)}.cs"]);

        Console.WriteLine("PASS engineering publication allowlist contract");
    }

    private static void Expect(bool expected, string scenario, string[]? paths)
    {
        var actual = EngineeringCodeGateway.ValidPaths(paths);
        if (actual != expected)
            throw new InvalidOperationException($"Publication allowlist contract failed ({scenario}): expected {expected}, got {actual}.");
    }
}
