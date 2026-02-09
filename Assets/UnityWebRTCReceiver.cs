using System;
using System.Text;
using System.Collections;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading;
using UnityEngine;
using Unity.WebRTC;

[Serializable]
public class WsEnvelope
{
    public string @event;   // "SIGNALING" | "MAPPING"
    public WsPayload payload;
}

[Serializable]
public class WsPayload
{
    public string type; // offer | answer | ice
    public string sdp;
    public IceCandidateDto candidate;

    // mapping
    public CornerDto[] corners; // TL, TR, BL, BR
}

[Serializable]
public class CornerDto { public float x; public float y; }

[Serializable]
public class IceCandidateDto
{
    public string candidate;
    public string sdpMid;
    public int sdpMLineIndex;
}

public class UnityWebRTCReceiver : MonoBehaviour
{
    [Header("Signaling")]
    public string wsUrl = "ws://localhost:8000/iconic";

    [Header("Render Target")]
    public MeshRenderer targetRenderer;   // Quad의 MeshRenderer

    [Header("Topology")]
    public int topologyId = 89;          // ✅ 고정
    public string role = "RECEIVER";     // ✅ Unity는 수신자 고정

    ClientWebSocket ws;
    CancellationTokenSource cts;
    readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();

    RTCPeerConnection pc;
    bool remoteDescSet = false;
    readonly ConcurrentQueue<RTCIceCandidate> pendingIce = new ConcurrentQueue<RTCIceCandidate>();

    Texture receivedTexture;
    CornerDto[] lastCorners;

    void Start()
    {
        Debug.Log("✅ UnityWebRTCReceiver Start()");

        if (targetRenderer == null)
        {
            Debug.LogError("❌ targetRenderer is null. Quad의 MeshRenderer를 Inspector에 지정하세요.");
            return;
        }

        StartCoroutine(WebRTC.Update());

        cts = new CancellationTokenSource();
        ws = new ClientWebSocket();
        StartCoroutine(ConnectWs());
    }

    IEnumerator ConnectWs()
    {
        var task = ws.ConnectAsync(new Uri(wsUrl), cts.Token);
        while (!task.IsCompleted) yield return null;

        Debug.Log("[WS] connected (Unity Receiver)");

        // ✅ (추가) JOIN 먼저 (topologyId=89 고정, Unity는 수신자)
        SendRawJson($"{{\"event\":\"JOIN\",\"payload\":{{\"topologyId\":{topologyId},\"role\":\"{role}\"}}}}");

        StartCoroutine(ReceiveLoop());

        SetupPeerConnection();
        Debug.Log("✅ PeerConnection ready. Waiting for OFFER from React...");
    }


    void SetupPeerConnection()
    {
        var config = new RTCConfiguration { iceServers = new RTCIceServer[0] };
        pc = new RTCPeerConnection(ref config);

        pc.OnIceCandidate = cand =>
        {
            if (cand == null) return;

            SendJson(new WsEnvelope
            {
                @event = "SIGNALING",
                payload = new WsPayload
                {
                    type = "ice",
                    candidate = new IceCandidateDto
                    {
                        candidate = cand.Candidate,
                        sdpMid = cand.SdpMid,
                        sdpMLineIndex = cand.SdpMLineIndex ?? 0
                    }
                }
            });
        };

        pc.OnConnectionStateChange = state =>
        {
            Debug.Log($"[WebRTC] state = {state}");
        };

        // ✅ 트랙 수신 (비디오)
        pc.OnTrack = e =>
        {
            if (e.Track is VideoStreamTrack v)
            {
                Debug.Log("🎥 Remote VideoStreamTrack received");

                // ✅ 프레임 들어오면 Texture로 받기
                v.OnVideoReceived += tex =>
                {
                    receivedTexture = tex;
                };
            }
        };
    }

    IEnumerator HandleOffer(string sdp)
    {
        var desc = new RTCSessionDescription { type = RTCSdpType.Offer, sdp = sdp };
        var op = pc.SetRemoteDescription(ref desc);
        yield return op;

        if (op.IsError)
        {
            Debug.LogError("❌ SetRemoteDescription(offer) failed: " + op.Error.message);
            yield break;
        }

        remoteDescSet = true;

        var answerOp = pc.CreateAnswer();
        yield return answerOp;

        if (answerOp.IsError)
        {
            Debug.LogError("❌ CreateAnswer failed: " + answerOp.Error.message);
            yield break;
        }

        var answerDesc = answerOp.Desc;

        var setLocalOp = pc.SetLocalDescription(ref answerDesc);
        yield return setLocalOp;

        if (setLocalOp.IsError)
        {
            Debug.LogError("❌ SetLocalDescription(answer) failed: " + setLocalOp.Error.message);
            yield break;
        }

        SendJson(new WsEnvelope
        {
            @event = "SIGNALING",
            payload = new WsPayload { type = "answer", sdp = answerDesc.sdp }
        });

        Debug.Log("📤 ANSWER sent (Unity)");

        // flush ICE
        while (pendingIce.TryDequeue(out var c))
        {
            pc.AddIceCandidate(c);
        }
    }

    void Update()
    {
        // WS inbox 처리
        while (inbox.TryDequeue(out var raw))
        {
            var msg = JsonUtility.FromJson<WsEnvelope>(raw);
            if (msg == null) continue;

            if (msg.@event == "SIGNALING" && msg.payload != null)
            {
                var p = msg.payload;

                if (p.type == "offer")
                {
                    Debug.Log("📥 OFFER received (Unity)");
                    StartCoroutine(HandleOffer(p.sdp));
                }
                else if (p.type == "ice" && p.candidate != null)
                {
                    var c = p.candidate;
                    var init = new RTCIceCandidateInit
                    {
                        candidate = c.candidate,
                        sdpMid = c.sdpMid,
                        sdpMLineIndex = c.sdpMLineIndex
                    };
                    var ice = new RTCIceCandidate(init);

                    if (!remoteDescSet) pendingIce.Enqueue(ice);
                    else pc.AddIceCandidate(ice);
                }
            }
            else if (msg.@event == "MAPPING" && msg.payload != null && msg.payload.corners != null)
            {
                lastCorners = msg.payload.corners;
                // ⚠️ 여기서 Unity Quad 워핑까지 하려면 추가 구현 필요(원하면 이어서 붙여줄게)
            }
        }

        // 받은 비디오 텍스처를 Quad에 적용
        if (receivedTexture != null && targetRenderer != null)
        {
            if (targetRenderer.material.mainTexture != receivedTexture)
                targetRenderer.material.mainTexture = receivedTexture;
        }
    }

    void SendJson(WsEnvelope env)
    {
        if (ws == null || ws.State != WebSocketState.Open) return;

        var json = JsonUtility.ToJson(env);
        var bytes = Encoding.UTF8.GetBytes(json);
        ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
    }

    void SendRawJson(string json)
    {
        if (ws == null || ws.State != WebSocketState.Open) return;

        var bytes = Encoding.UTF8.GetBytes(json);
        ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
    }


    IEnumerator ReceiveLoop()
    {
        var buffer = new byte[64 * 1024];
        while (ws != null && ws.State == WebSocketState.Open)
        {
            var result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
            while (!result.IsCompleted) yield return null;

            inbox.Enqueue(Encoding.UTF8.GetString(buffer, 0, result.Result.Count));
        }
    }

    void OnDestroy()
    {
        try
        {
            pc?.Close();
            pc?.Dispose();

            ws?.Dispose();
            cts?.Cancel();
        }
        catch { }
    }
}
