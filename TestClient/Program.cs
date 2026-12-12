using System.Net.Sockets;
using Protocol;

namespace TestClient;

class Program
{
    public static bool IsJoinedRoom = false;

    // 인자 없음/옵션 → 부하 테스터, "db" → 기존 시트 덤프
    static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "db")
        {
            await DumpSheetData();
            return 0;
        }

        if (LoadTestOptions.IsUsageRequest(args))
        {
            LoadTestOptions.PrintUsage();
            return 0;
        }

        LoadTestOptions options = LoadTestOptions.Parse(args);

        if (options.Error != null)
        {
            Console.WriteLine(options.Error);
            LoadTestOptions.PrintUsage();
            return 1;
        }

        return await LoadTester.RunAsync(options);
    }

    static async Task DumpSheetData()
    {
        string url = "https://script.google.com/macros/s/AKfycbzTL3tVHIradyC9ZqIlz5agPNYQIhtxsQUYsWCxlvweYUPtpdaZEPfMzL8budqDN-t4/exec";
        string ingredient = "?exportSheet=Ingredient";
        string ingredientCombination = "?exportSheet=IngredientCombination";
        using HttpClient client = new();

        try
        {
            string json = await client.GetStringAsync(url + ingredient);

            Console.WriteLine("=== RESPONSE ===");
            Console.WriteLine(json);

            json = await client.GetStringAsync(url + ingredientCombination);

            Console.WriteLine("=== RESPONSE ===");
            Console.WriteLine(json);
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR:");
            Console.WriteLine(ex.Message);
        }
    }


    //static async Task Main(string[] args)
    //{
    //    Console.WriteLine(typeof(ChatMessagePacket).Assembly.Location);
    //    var client = new TcpClient();
    //    await client.ConnectAsync("127.0.0.1", 4040);

    //    Console.WriteLine("Connected to server");

    //    var stream = client.GetStream();

    //    PacketReceiver packetReceiver = new();

    //    _ = Task.Run(async () =>
    //    {
    //        try
    //        {
    //            await packetReceiver.StartAsync(stream);
    //        }
    //        catch (Exception e)
    //        {
    //            Console.WriteLine($"[Disconnected] {e.Message}");
    //            Environment.Exit(0);
    //        }
    //    });

    //    // 메시지 입력
    //    while (true)
    //    {
    //        var input = Console.ReadLine();

    //        Console.SetCursorPosition(0, Console.CursorTop - 1);
    //        Console.Write("\r" + new string(' ', Console.BufferWidth) + "\r");
    //        Console.SetCursorPosition(0, Console.CursorTop);

    //        if (string.IsNullOrEmpty(input))
    //            continue;

    //        byte[] data;

    //        if (input[0] == '/')
    //        {
    //            string[] command = input.Split(" ");

    //            switch (command[0])
    //            {
    //                case "/create":
    //                    CreateRoomPacket createRoomPacket = new();
    //                    data = PacketSerializer.Serialize(createRoomPacket);

    //                    break;

    //                case "/enter":
    //                    JoinRoomPacket joinRoomPacket = new()
    //                    {
    //                        RoomId = command[1]
    //                    };
    //                    data = PacketSerializer.Serialize(joinRoomPacket);

    //                    break;

    //                case "/rooms":
    //                    GetRoomPacket getRoomPacket = new();
    //                    data = PacketSerializer.Serialize(getRoomPacket);

    //                    break;

    //                case "/exit":
    //                    LeaveRoomPacket leaveRoomPacket = new();
    //                    data = PacketSerializer.Serialize(leaveRoomPacket);
    //                    break;

    //                default:
    //                    continue;
    //            }
    //        }
    //        else if (IsJoinedRoom)
    //        {
    //            ChatMessagePacket chatPacket = new()
    //            {
    //                Message = input
    //            };
    //            data = PacketSerializer.Serialize(chatPacket);
    //        }
    //        else
    //        {
    //            continue;
    //        }

    //        await stream.WriteAsync(data);
    //    }
    //}
}