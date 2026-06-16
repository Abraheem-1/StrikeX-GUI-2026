// ✅ RosBridgeClient.cs — With Auto-Reconnect
using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json.Linq;
using WebSocketSharp;

public class RosBridgeClient : IDisposable
{
    private WebSocket ws;
    private string ipAddress;
    private bool isReconnecting = false;

    private Dictionary<string, Action<JObject>> topicHandlers = new();

    public bool IsConnected => ws != null && ws.IsAlive;

    // ✅ Constructor
    public RosBridgeClient(string ipAddress)
    {
        this.ipAddress = ipAddress;
        Connect();
    }

    // ✅ Main connection logic
    private void Connect()
    {
        ws = new WebSocket($"ws://{ipAddress}:9090");

        ws.OnOpen += (s, e) =>
        {
            Console.WriteLine("✅ WebSocket Connected!");
            isReconnecting = false;

            // 🔁 Re-subscribe to topics after reconnect
            foreach (var topic in topicHandlers.Keys)
            {
                var subscribeMsg = new
                {
                    op = "subscribe",
                    topic = topic
                };

                Send(Newtonsoft.Json.JsonConvert.SerializeObject(subscribeMsg));
                Console.WriteLine($"🔁 Re-subscribed to {topic}");
            }
        };

        ws.OnError += (s, e) =>
        {
            Console.WriteLine("❌ Error: " + e.Message);
        };

        ws.OnClose += (s, e) =>
        {
            Console.WriteLine("❌ Connection closed: " + e.Reason);
            StartReconnect();
        };

        ws.OnMessage += (s, e) => HandleMessage(e.Data);

        try
        {
            ws.Connect();
        }
        catch (Exception ex)
        {
            Console.WriteLine("❌ Initial connection failed: " + ex.Message);
            StartReconnect();
        }
    }

    // ✅ Reconnect loop (non-blocking)
    private void StartReconnect()
    {
        if (isReconnecting) return;

        isReconnecting = true;

        new Thread(() =>
        {
            while (!IsConnected)
            {
                Console.WriteLine("🔄 محاولة إعادة الاتصال...");
                try
                {
                    Thread.Sleep(2000);
                    Connect();
                }
                catch
                {
                    // ignore and retry
                }
            }
        })
        { IsBackground = true }.Start();
    }

    // ✅ Subscribe
    public void Subscribe(string topic, Action<JObject> handler)
    {
        topicHandlers[topic] = handler;

        var subscribeMsg = new
        {
            op = "subscribe",
            topic = topic
        };

        Send(Newtonsoft.Json.JsonConvert.SerializeObject(subscribeMsg));
        Console.WriteLine($"✅ Subscribed to {topic}");
    }

    // ✅ Publish
    public void Publish(string topic, JObject message)
    {
        var publishMsg = new
        {
            op = "publish",
            topic = topic,
            msg = message
        };

        Send(Newtonsoft.Json.JsonConvert.SerializeObject(publishMsg));
        Console.WriteLine($"✅ Published to {topic}");
    }

    // ✅ Handle incoming messages
    private void HandleMessage(string msg)
    {
        try
        {
            var json = JObject.Parse(msg);
            var topic = json["topic"]?.ToString();

            if (topic != null && topicHandlers.ContainsKey(topic))
            {
                topicHandlers[topic]?.Invoke(json["msg"] as JObject);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("❌ Message parsing error: " + ex.Message);
        }
    }

    // ✅ Send message safely
    private void Send(string msg)
    {
        if (IsConnected)
        {
            ws.Send(msg);
            Console.WriteLine("📤 Sent: " + msg);
        }
        else
        {
            Console.WriteLine("⚠️ Cannot send, not connected.");
        }
    }

    // ✅ Dispose
    public void Dispose()
    {
        if (ws != null)
        {
            ws.Close();
            ws = null;
            Console.WriteLine("✅ WebSocket closed.");
        }
    }
}