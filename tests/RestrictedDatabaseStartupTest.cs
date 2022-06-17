using System;
using chess_air_Server;

// Run after an administrator has provisioned the schema and granted the
// restricted role access; no CREATE or table ownership should be required.
class RestrictedDatabaseStartupTest
{
    static int Main()
    {
        DBH.InitializeAuthenticationFunctions();
        DBH.InitializeRememberedLogins();
        Console.WriteLine("Restricted database startup passed.");
        return 0;
    }
}
