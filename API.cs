using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace YandereAutoDownloader
{
    public static class Yandere
    {
        public static async Task<JsonArray> GetPosts(int limit, int page, int httptimeout)
        {
            JsonArray? tmp = null;

            var httpClient = new HttpClient();
            httpClient.Timeout = TimeSpan.FromSeconds(httptimeout);
            httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            httpClient.DefaultRequestHeaders.Add("sec-ch-ua", "\"Chromium\";v=\"136\", \"Google Chrome\";v=\"136\", \"Not.A/Brand\";v=\"99\"");
            while (tmp is null)
            {
                try
                {
                    HttpResponseMessage responseMessage = await httpClient.SendAsync(new HttpRequestMessage
                    {
                        Method = HttpMethod.Get,
                        RequestUri = new Uri($"https://yande.re/post.json?limit={limit}&page={page}"),
                    });
                    tmp = JsonNode.Parse(await responseMessage.Content.ReadAsStringAsync())!.AsArray();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[API] Failed get API because {ex.Message}");
                }
            }
            return tmp;
        }
        public static async Task<int> Download(string url, string save,int httptimeout)
        {
            FileStream fs = new(save, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            while (true)
            {
                var httpClient = new HttpClient();
                httpClient.Timeout = TimeSpan.FromSeconds(httptimeout);
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                httpClient.DefaultRequestHeaders.Add("sec-ch-ua", "\"Chromium\";v=\"136\", \"Google Chrome\";v=\"136\", \"Not.A/Brand\";v=\"99\"");
                try
                {
                    fs.Position = 0;
                    HttpResponseMessage response = await httpClient.SendAsync(new HttpRequestMessage
                    {
                        Method = HttpMethod.Get,
                        RequestUri = new Uri(url),
                    });
                    if (response.StatusCode != System.Net.HttpStatusCode.OK)
                    {
                        if ((int)response.StatusCode == 404)
                        {
                            Console.WriteLine("[Downloader] Server returned 404.Ignored this file...");
                            fs.Write(new byte[] { 0x34, 0x30, 0x34 });
                            break;
                        }
                        else
                        {
                            throw new Exception($"server error {response.StatusCode}({(int)response.StatusCode})");
                        }
                    }
                    using (Stream contentStream = await response.Content.ReadAsStreamAsync())
                    {
                        byte[] buffer = new byte[65536];
                        int bytesRead;
                        while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await fs.WriteAsync(buffer, 0, bytesRead);
                        }
                    }
                    Console.WriteLine($"[Downloader] '{Path.GetFileName(fs.Name)}'({fs.Length}B) finished.");
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Downloader] Failed because {ex.Message}");
                }
            }
            fs.Dispose();
            return 0;
        }
        public static int GetLastIdFromPosts(JsonArray ja)
        {
            return (int)ja[0]!["id"]!;
        }
        public static int GetFirstIdFromPosts(JsonArray ja)
        {
            return (int)ja[ja.Count - 1]!["id"]!;
        }
        public struct Post
        {
            public int Id;
            public string Url;
            public string FileName;
            public JsonNode Raw;
        }
    }
}
