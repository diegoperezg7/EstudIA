using System.Text;

namespace EstudIA.Study;

/// <summary>
/// La forma del JSON que se pide al modelo: sirve a la vez para explicársela (en el mensaje de sistema) y para
/// obligarle a cumplirla (gramática GBNF de llama.cpp). Un modelo pequeño, sin gramática, a veces se inventa campos o
/// deja el JSON a medias.
/// </summary>
public sealed record Shape(IReadOnlyList<Field> Fields)
{
    public Shape(params Field[] fields) : this((IReadOnlyList<Field>)fields) { }

    public string Describe(string indent = "")
    {
        var sb = new StringBuilder();
        foreach (var f in Fields)
        {
            var kind = f.Kind switch
            {
                FieldKind.Text => "texto",
                FieldKind.TextList => "lista de textos",
                _ => "lista de objetos",
            };
            sb.Append(indent).Append($"- \"{f.Name}\" ({kind}): {f.Description}\n");
            if (f.Item is not null) sb.Append(f.Item.Describe(indent + "  "));
        }
        return sb.ToString();
    }

    public string Grammar()
    {
        var rules = new List<string>();
        var root = Object(this, "root", rules);
        rules.Insert(0, $"root ::= {root}");
        rules.Add("""str ::= "\"" ( [^"\\\x7F\x00-\x1F] | "\\" ( ["\\/bfnrt] | "u" [0-9a-fA-F]{4} ) )* "\"" """.TrimEnd());
        rules.Add("""strs ::= "[" ws ( str ( ws "," ws str )* )? ws "]" """.TrimEnd());
        rules.Add("""strs1 ::= "[" ws str ( ws "," ws str )* ws "]" """.TrimEnd());
        rules.Add("""ws ::= [ \n]{0,8}""");
        return string.Join('\n', rules) + "\n";
    }

    private static string Object(Shape s, string name, List<string> rules)
    {
        var parts = new List<string>();
        foreach (var f in s.Fields)
        {
            var value = f.Kind switch
            {
                FieldKind.Text when f.Options is { Count: > 0 } o => "( " + string.Join(" | ", o.Select(x => $"\"\\\"{x}\\\"\"")) + " )",
                FieldKind.Text => "str",
                FieldKind.TextList => f.NonEmpty ? "strs1" : "strs",
                _ => ObjectList(f, $"{name}-{f.Name.Replace('_', '-')}", rules),
            };
            parts.Add($"\"\\\"{f.Name}\\\"\" ws \":\" ws {value}");
        }
        return "\"{\" ws " + string.Join(" ws \",\" ws ", parts) + " ws \"}\"";
    }

    private static string ObjectList(Field f, string name, List<string> rules)
    {
        rules.Add($"{name} ::= {Object(f.Item!, name, rules)}");
        var items = $"{name} ( ws \",\" ws {name} )*";
        return f.NonEmpty ? $"\"[\" ws {items} ws \"]\"" : $"\"[\" ws ( {items} )? ws \"]\"";
    }
}

public enum FieldKind { Text, TextList, ObjectList }

/// <param name="NonEmpty">La gramática exige al menos un elemento: un modelo pequeño a veces cierra la lista sin escribir nada.</param>
/// <param name="Options">Si hay, el texto solo puede ser uno de estos valores.</param>
public sealed record Field(string Name, FieldKind Kind, string Description, Shape? Item = null, bool NonEmpty = false,
                           IReadOnlyList<string>? Options = null)
{
    public static Field Choice(string name, string description, params string[] options) =>
        new(name, FieldKind.Text, description, Options: options);
    public static Field Text(string name, string description) => new(name, FieldKind.Text, description);
    public static Field Texts(string name, string description, bool nonEmpty = false) => new(name, FieldKind.TextList, description, NonEmpty: nonEmpty);
    public static Field Objects(string name, string description, Shape item, bool nonEmpty = false) => new(name, FieldKind.ObjectList, description, item, nonEmpty);
}
