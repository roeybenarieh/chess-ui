using System;
using chess_air_Server;

class RememberedTokenTest
{
    static int Main()
    {
        string first = RememberedToken.Create();
        string second = RememberedToken.Create();
        if (!RememberedToken.IsValid(first) || first == second)
            throw new Exception("Remembered tokens must be unique 256-bit lowercase hex strings.");
        if (RememberedToken.IsValid(null) || RememberedToken.IsValid(first.ToUpperInvariant()) ||
            RememberedToken.IsValid(first + "\n") || RememberedToken.IsValid("short"))
            throw new Exception("Malformed tokens must be rejected.");
        if (RememberedToken.Hash(new string('a', 64)) !=
            "ffe054fe7ae0cb6dc65c3af9b61d5209f439851db43d0ba5997337df154668eb")
            throw new Exception("Only the SHA-256 digest should be stored.");
        Console.WriteLine("Remembered token tests passed.");
        return 0;
    }
}
