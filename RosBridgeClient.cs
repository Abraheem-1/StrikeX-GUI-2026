// ✅ RosBridgeClient.cs — auto-reconnect, subscription retry, multi-handler topics
//
// THREE BUGS FIXED, all of which produced silent failure rather than an error:
//
//   1. SUBSCRIPTIONS WERE LOST ON A COLD START. rosbridge refuses a subscribe
//      to a topic that has not been advertised yet:
//
//        subscribe: Cannot infer topic type for topic /perception/targets
//                   as it is not yet advertised
//
//      The launch file brings rosbridge up seconds before perception_node
//      finishes loading TensorRT, so a GUI that connects in that window loses
//      EVERY subscription for the rest of the session, with no sign of it on
//      screen. The client ignored the error entirely.
//
//      Subscriptions are now RETRIED until each topic actually delivers a
//      message, or until the attempt cap is reached.
//
//   2. Send() DROPPED any message issued before the socket was up. Sends are
//      now queued and flushed on open.
//
//   3. Subscribe() did `topicHandlers[topic] = handler`, which OVERWRITES.
//      Opening the V2 panel silently stole the main window's callbacks for
//      the rest of the session. Handlers are now a LIST per topic.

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
    private bool disposed = false;

    // Several callers may want the same topic. One handler per topic meant
    // the last subscriber won and the others went dead.
    private readonly Dictionary<string, List<Action<JObject>>> topicHandlers = new();

    // A topic moves in here the first time it actually delivers a message.
    // Until then we assume the subscription may have been refused.
    private readonly HashSet<string> confirmedTopics = new();
    private readonly Dictionary<string, int> subscribeAttempts = new();

    // Messages issued while the socket is down. Flushed in order on open.
    private readonly List<string> pendingSends = new();

    private readonly object gate = new object();

    private Thread retryThread;

    /// How long to keep retrying a subscription that has produced no data.
    /// 40 attempts at 3 s covers a two minute cold start, far longer than the
    /// Jetson takes to bring every node up.
    private const int MaxSubscribeAttempts = 40;
    private const int RetryIntervalMs = 3000;

    public bool IsConnected => ws != null && ws.IsAlive;

    /// Topics that have never delivered a message. Useful for diagnostics: if
    /// this is non-empty long after startup, something is not publishing.
    public List<string> SilentTopics()
    {
        lock (gate)
        {
            var result = new List<string>();
            foreach (var t in topicHandlers.Keys)
                if (!confirmedTopics.Contains(t))
                    result.Add(t);
            return result;
        }
    }

    // ✅ Constructor
    public RosBridgeClient(string ipAddress)
    {
        this.ipAddress = ipAddress;
        Connect();
        StartRetryLoop();
    }

    // ✅ Main connection logic
    private void Connect()
    {
        var socket = new WebSocket($"ws://{ipAddress}:9090");

        socket.OnOpen += (s, e) =>
        {
            Console.WriteLine("✅ WebSocket Connected!");
            isReconnecting = false;

            // A reconnect means rosbridge may be a fresh process, so nothing
            // is confirmed any more and every topic goes back into retry.
            List<string> toSend = new List<string>();

            lock (gate)
            {
                confirmedTopics.Clear();
                subscribeAttempts.Clear();

                foreach (var topic in topicHandlers.Keys)
                {
                    subscribeAttempts[topic] = 1;
                    toSend.Add(Newtonsoft.Json.JsonConvert.SerializeObject(
                        new { op = "subscribe", topic = topic }));
                }

                toSend.AddRange(pendingSends);
                pendingSends.Clear();
            }

            foreach (var msg in toSend)
            {
                try { socket.Send(msg); }
                catch (Exception ex) { Console.WriteLine("❌ Flush failed: " + ex.Message); }
            }

            Console.WriteLine($"🔁 Sent {toSend.Count} message(s) on open");
        };

        socket.OnError += (s, e) =>
        {
            Console.WriteLine("❌ Error: " + e.Message);
        };

        socket.OnClose += (s, e) =>
        {
            Console.WriteLine("❌ Connection closed: " + e.Reason);
            StartReconnect();
        };

        socket.OnMessage += (s, e) => HandleMessage(e.Data);

        ws = socket;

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
        if (disposed) return;
        if (isReconnecting) return;

        isReconnecting = true;

        new Thread(() =>
        {
            while (!disposed && !IsConnected)
            {
                Console.WriteLine("🔄 Reconnecting to rosbridge...");
                try
                {
                    Thread.Sleep(2000);
                    if (disposed) break;
                    Connect();
                }
                catch
                {
                    // ignore and retry
                }
            }
            isReconnecting = false;
        })
        { IsBackground = true }.Start();
    }

    /// Re-sends subscriptions that have never produced a message.
    ///
    /// rosbridge answers a subscribe for an unadvertised topic with an error
    /// and then forgets about it -- there is no deferred registration. The
    /// only way to recover is to ask again once the publisher exists, so this
    /// keeps asking until data actually arrives.
    private void StartRetryLoop()
    {
        retryThread = new Thread(() =>
        {
            while (!disposed)
            {
                Thread.Sleep(RetryIntervalMs);
                if (disposed) break;
                if (!IsConnected) continue;

                var retry = new List<string>();

                lock (gate)
                {
                    foreach (var topic in topicHandlers.Keys)
                    {
                        if (confirmedTopics.Contains(topic)) continue;

                        subscribeAttempts.TryGetValue(topic, out int n);
                        if (n >= MaxSubscribeAttempts)
                        {
                            if (n == MaxSubscribeAttempts)
                            {
                                subscribeAttempts[topic] = n + 1;   // log once
                                Console.WriteLine(
                                    $"⚠️ Giving up re-subscribing to {topic}: no data after "
                                    + MaxSubscribeAttempts + " attempts. Is anything publishing it?");
                            }
                            continue;
                        }

                        subscribeAttempts[topic] = n + 1;
                        retry.Add(topic);
                    }
                }

                foreach (var topic in retry)
                {
                    try
                    {
                        ws.Send(Newtonsoft.Json.JsonConvert.SerializeObject(
                            new { op = "subscribe", topic = topic }));
                        Console.WriteLine($"🔁 Re-subscribing to {topic} (no data yet)");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"❌ Re-subscribe failed for {topic}: {ex.Message}");
                    }
                }
            }
        })
        { IsBackground = true };

        retryThread.Start();
    }

    // ✅ Subscribe. Additive: several handlers may share one topic.
    public void Subscribe(string topic, Action<JObject> handler)
    {
        if (handler == null) return;

        bool isNewTopic;
        lock (gate)
        {
            if (!topicHandlers.TryGetValue(topic, out var list))
            {
                list = new List<Action<JObject>>();
                topicHandlers[topic] = list;
                subscribeAttempts[topic] = 1;
                isNewTopic = true;
            }
            else
            {
                isNewTopic = false;
            }

            if (!list.Contains(handler))
                list.Add(handler);
        }

        if (isNewTopic)
        {
            Send(Newtonsoft.Json.JsonConvert.SerializeObject(
                new { op = "subscribe", topic = topic }));
            Console.WriteLine($"✅ Subscribed to {topic}");
        }
        else
        {
            Console.WriteLine($"✅ Added handler for {topic}");
        }
    }

    /// Removes one handler without disturbing the others on that topic.
    public void Unsubscribe(string topic, Action<JObject> handler)
    {
        lock (gate)
        {
            if (topicHandlers.TryGetValue(topic, out var list))
                list.Remove(handler);
        }
    }

    // ✅ Publish
    public void Publish(string topic, JObject message)
    {
        Send(Newtonsoft.Json.JsonConvert.SerializeObject(
            new { op = "publish", topic = topic, msg = message }));
        Console.WriteLine($"✅ Published to {topic}");
    }

    // ✅ Handle incoming messages
    private void HandleMessage(string msg)
    {
        try
        {
            var json = JObject.Parse(msg);

            // rosbridge reports a refused subscription as an op=status frame.
            // Worth seeing in the console rather than swallowing silently.
            var op = json["op"]?.ToString();
            if (op == "status")
            {
                string level = json["level"]?.ToString() ?? "info";
                if (level == "error" || level == "warning")
                    Console.WriteLine($"⚠️ rosbridge {level}: {json["msg"]}");
                return;
            }

            var topic = json["topic"]?.ToString();
            if (topic == null) return;

            Action<JObject>[] handlers;
            lock (gate)
            {
                if (!topicHandlers.TryGetValue(topic, out var list) || list.Count == 0)
                    return;

                // Data arrived, so the subscription took. Stop retrying it.
                if (confirmedTopics.Add(topic))
                    Console.WriteLine($"📥 First message on {topic}");

                handlers = list.ToArray();   // copy: a handler may subscribe
            }

            var payload = json["msg"] as JObject;
            foreach (var h in handlers)
            {
                try { h(payload); }
                catch (Exception ex)
                {
                    Console.WriteLine($"❌ Handler error on {topic}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("❌ Message parsing error: " + ex.Message);
        }
    }

    // ✅ Send, queueing if the socket is not up yet
    private void Send(string msg)
    {
        if (disposed) return;

        if (IsConnected)
        {
            try
            {
                ws.Send(msg);
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ Send failed, queueing: " + ex.Message);
            }
        }

        lock (gate)
        {
            if (pendingSends.Count >= 200)
                pendingSends.RemoveAt(0);
            pendingSends.Add(msg);
        }

        Console.WriteLine("⏳ Queued until connected.");
    }

    // ✅ Dispose
    public void Dispose()
    {
        disposed = true;
        if (ws != null)
        {
            try { ws.Close(); } catch { }
            ws = null;
            Console.WriteLine("✅ WebSocket closed.");
        }
    }
}
