namespace PawsOff.Core;

/// <summary>Метка из двух слов. Порядок слов не менять: у людей сменились бы метки. Русские существительные мужского рода.</summary>
public static class PinMark
{
    private static readonly string[] RuFirst =
        ["рыжий", "синий", "тихий", "быстрый", "круглый", "мокрый", "старый", "полосатый", "горячий", "ленивый", "звонкий", "лунный", "колючий", "сонный", "мятный", "серый"],
        RuSecond = ["фонарь", "кактус", "чайник", "трамвай", "барабан", "зонтик", "маяк", "глобус", "самовар", "башмак", "пирог", "якорь", "рояль", "валенок", "компас", "будильник",
            "арбуз", "вулкан", "самокат", "телескоп", "ананас", "парус", "сундук", "свисток", "лимон", "гамак", "веник", "кувшин", "желудь", "пингвин", "жираф", "колокол"],
        EnFirst = ["ginger", "blue", "quiet", "quick", "round", "wet", "old", "striped", "hot", "lazy", "ringing", "lunar", "prickly", "sleepy", "minty", "grey"],
        EnSecond = ["lantern", "cactus", "kettle", "tram", "drum", "umbrella", "lighthouse", "globe", "samovar", "shoe", "pie", "anchor", "piano", "boot", "compass", "alarm clock",
            "watermelon", "volcano", "scooter", "telescope", "pineapple", "sail", "chest", "whistle", "lemon", "hammock", "broom", "jug", "acorn", "penguin", "giraffe", "bell"];

    public static int Count => RuFirst.Length * RuSecond.Length;

    public static string Text(int mark, bool russian)
    {
        var (first, second) = russian ? (RuFirst, RuSecond) : (EnFirst, EnSecond);
        return first[mark % first.Length] + " " + second[mark / first.Length % second.Length];
    }
}
