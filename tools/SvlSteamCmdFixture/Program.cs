// 仅用于 SVL SteamCMD 登录管道测试的本地 MOCK，不访问 Steam 网络。
if (args.Contains("+quit") && !args.Contains("+login"))
{
    Console.WriteLine("SteamCMD fixture ready");
    return 0;
}
if (!args.Contains("+login"))
{
    Console.Error.WriteLine("Invalid fixture command");
    return 5;
}
if (args.Any(arg => arg.Contains("SvlSecret!", StringComparison.Ordinal) ||
                    arg.Contains("ABCD123", StringComparison.Ordinal)))
{
    Console.Error.WriteLine("Sensitive data was passed in argv");
    return 6;
}
Console.Write("Password: ");
Console.Out.Flush();
var password = Console.ReadLine();
if (password != "SvlSecret!123")
{
    Console.Error.WriteLine("FAILED login: Invalid Password");
    return 5;
}
Console.Write("Steam Guard code: ");
Console.Out.Flush();
var guard = Console.ReadLine();
if (guard != "ABCD123")
{
    Console.Error.WriteLine("Steam Guard: enter two-factor code");
    return 5;
}
// 故意模拟外部程序回显，验证 SVL 的 UI 日志确实过滤敏感字段。
Console.WriteLine("Echo password: " + password);
Console.WriteLine("Echo guard: " + guard);
Console.WriteLine("Waiting for user info...OK");
return 0;
