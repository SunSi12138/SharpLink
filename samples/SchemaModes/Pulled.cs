using SchemaModes;

if (Typed.Fingerprint != args[1])
    throw new InvalidDataException("The recompiled CLI contract does not match the server fingerprint.");
await Typed.CallAsync(int.Parse(args[0]));
Console.WriteLine($"Mode 1 passed with owner {Typed.Fingerprint}.");
