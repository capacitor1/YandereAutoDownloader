using System.Text.Json;
using System.Text.Json.Nodes;
using YandereAutoDownloader;
//config
string _dir = "YandereAutoDownloader_Files";
int _httptimeout = 10;
int _interval = 1;
if (File.Exists("YandereAutoDownloader.config"))
{
    string[] cs = File.ReadAllLines("YandereAutoDownloader.config");
    if (cs[0] != "[YandereAutoDownloader.Config]")
    {
        Console.WriteLine("[Config] Invalid config file.");
        return;
    }
    foreach (string cs2 in cs)
    {
        if(cs2.StartsWith("Path=")) _dir = cs2[5..];
        else if(cs2.StartsWith("Interval=")) _interval = int.Parse(cs2[9..]);
        else if(cs2.StartsWith("HttpTimeout=")) _httptimeout = int.Parse(cs2[12..]);
    }
    Console.WriteLine($"[Config] Curret config: Path={_dir}; Interval={_interval}; HttpTimeout={_httptimeout};");
}
//init
Directory.CreateDirectory(_dir);
JsonSerializerOptions _options = new JsonSerializerOptions
{
    WriteIndented = true
};
Console.WriteLine("[Info] Input offset post ID:");
bool result = int.TryParse(Console.ReadLine(), out int _startid);
if(_startid == 0 || !result)
{
    Console.WriteLine("[Info] Invalid value.The offset will be the last post ID.");
}
//
Console.WriteLine("\r\n[Info] Starting...");

var mainTask = Task.Run(() =>
{
    int thisid = 0;
    while (true)
    {
        //main
        thisid = Yandere.GetLastIdFromPosts(Yandere.GetPosts(1,1, _httptimeout).Result);
        if (_startid <= 0) _startid = thisid;
        Console.WriteLine($"-------------------------START-------------------------\r\n[Info] Checked posts update: {thisid} .Will download {thisid - _startid} posts.");
        JsonArray thisposts;
        List<Yandere.Post> posts = [];
        int tmppage = 1;
        while (true)
        {
            thisposts = Yandere.GetPosts(100, tmppage, _httptimeout).Result;
            int _id;
            foreach (var post in thisposts)
            {
                _id = (int)post!["id"]!;
                if (_id <= _startid) continue;
                posts.Add(new Yandere.Post
                {
                    Id = _id,
                    FileName = $"{_id}.{(string)post!["file_ext"]!}",
                    Url = (string)post!["file_url"]!,
                    Raw = post
                });
            }
            if(Yandere.GetFirstIdFromPosts(thisposts) <= _startid + 1)
            {
                break;
            }
            else
            {
                tmppage++;
            }
        }
        Console.WriteLine($"[Info] Fetched {posts.Count} posts.");
        foreach (var post in posts)
        {
            File.WriteAllText(Path.Combine(_dir,$"{post.Id}.json"), JsonSerializer.Serialize(post.Raw,_options));
            _ = Yandere.Download(post.Url, Path.Combine(_dir, post.FileName), _httptimeout).Result;
        }
        //finish
        _startid = thisid;
        Console.WriteLine($"--------------------------END--------------------------");
        //wait
        for (int i = 0; i < _interval; i++)
        {
            Thread.Sleep(3600 * 1000);
        }
    }
});
while (true)
{
    string ip = Console.ReadLine()!;
}