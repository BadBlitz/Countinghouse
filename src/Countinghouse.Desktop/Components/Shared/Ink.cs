namespace Countinghouse.Desktop.Components.Shared;

// Red ink means a negative amount, and nothing else.
public static class Ink
{
    public static string For(decimal amount) => amount < 0m ? "text-danger" : "";
}
