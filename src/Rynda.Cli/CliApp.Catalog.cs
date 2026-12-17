using System.CommandLine;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

public static partial class CliApp
{
    static void AddCatalogCommand(RootCommand root, Option<bool> json, TextWriter o, TextWriter e,
        CliEnvironment env, Func<ParseResult, Session> open)
    {
        var section = new Argument<string?>(Tr("раздел"))
        {
            Arity = ArgumentArity.ZeroOrOne, Description = Tr("Код или полное название раздела"),
        };
        var query = new Argument<string?>(Tr("поиск"))
        {
            Arity = ArgumentArity.ZeroOrOne, Description = Tr("Поиск по названию, адресу, тегам и заметке в выбранном разделе"),
        };
        var search = new Option<string?>("--search") { Description = Tr("Поиск по всем разделам") };
        var command = new Command("catalog", Tr("Каталог сайтов и админок")) { section, query, search };
        command.Validators.Add(p =>
        {
            if (p.GetValue(search) is not null && p.GetValue(section) is not null)
                p.AddError(Tr("Укажите либо раздел с поиском, либо --search для поиска по всему каталогу."));
        });
        root.Subcommands.Add(command);

        command.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = open(p);
            var (data, reason) = await new CatalogSource(s.Api, s.Cache, env.Time).ReadAsync(ct);
            Warn(e, s);

            var groups = data.Value.Groups;
            var items = data.Value.Items;
            var name = p.GetValue(section)?.Trim();
            if (name is not null)
            {
                var byCode = groups.FirstOrDefault(g => string.Equals(g.Code, name, StringComparison.OrdinalIgnoreCase));
                var folded = FoldYo(name);
                var matches = byCode is not null ? [byCode] : groups.Where(g =>
                    string.Equals(FoldYo(g.Title), folded, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                {
                    Format.CatalogSectionError(e, data, reason, env, name, matches);
                    return Failed;
                }
                groups = matches;
                items = items.Where(i => i.GroupId == matches[0].Id).ToArray();
            }

            var term = (p.GetValue(query) ?? p.GetValue(search))?.Trim();
            if (term is { Length: > 0 })
            {
                var folded = FoldYo(term);
                bool Contains(string? text) => text is not null && FoldYo(text).Contains(folded, StringComparison.OrdinalIgnoreCase);
                items = items.Where(i => Contains(i.Title) || Contains(i.Url) || Contains(i.Note) || i.Tags.Any(Contains)).ToArray();
                if (name is null)
                {
                    var foundGroups = items.Select(i => i.GroupId).ToHashSet();
                    groups = groups.Where(g => foundGroups.Contains(g.Id)).ToArray();
                }
            }

            var filtered = data with { Value = data.Value with { Groups = groups, Items = items } };
            if (p.GetValue(json)) Json(o, filtered, reason);
            else Format.Catalog(o, filtered, reason, env, term is { Length: > 0 });
            return data.Origin == DataOrigin.Live ? Ok : Stale;
        }));
    }

    static string FoldYo(string text) => text.Replace('ё', 'е').Replace('Ё', 'Е');
}
