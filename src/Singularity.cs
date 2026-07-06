using System.Collections.Generic;
using UnityEngine;

// SINGULARITY — top-down 3D twin-stick wave survivor with a GRAVITY-WELL core.
// You only MOVE (drag = floating joystick, or WASD/arrows). You do NOT shoot. Instead your core
// emits a persistent GRAVITY WELL: nearby enemies are sucked inward on a spiraling accretion and
// ground up in a CRUSH RING just outside you, which chips their HP and fills a CHARGE meter.
// When CHARGE fills the well COLLAPSES into a NOVA that vaporizes the whole compressed cluster —
// the more you herd in before it blows, the bigger the multi-kill and XP shower. Kills chain a
// COMBO; sustained collapses ignite OVERLOAD (bigger, hungrier well). Each LEVEL-UP freezes the
// world to DRAFT 1 of 3 gravity upgrades. Survive.
//
// Distinct from the other survivors in the ledger: neon-swarm (auto bullets), star-eater (passive
// aura), ember-loop (burning trail), storm-coil (chain lightning). Here the core is HERD → COMPRESS
// → COLLAPSE: you actively gather the swarm into a kill-zone and detonate it. Skill = positioning
// the densest part of the swarm into the well and surviving the pile-up until the nova vents it.
//
// 100% code-generated so it renders reliably in WebGL with engine-code stripping disabled:
//   * NO Rigidbody / NO colliders anywhere — pure Transform + distance tests (coin-cruiser lesson).
//   * Particles / juice go through Juice (CreatePrimitive-based, strip-safe).
//   * Default scene camera/light are stripped and rebuilt so we never double-light or shoot the
//     wrong camera (AutoShot reads Camera.main).
public class Singularity : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__Singularity");
        go.AddComponent<Singularity>();
        DontDestroyOnLoad(go);
    }

    // ---- arena / tuning ----
    const float ARENA_R   = 40f;
    const float PLAYER_R  = 0.72f;    // player contact radius (enemies here hurt you)
    const float MOVE_BASE = 8.0f;
    const float SPAWN_RING = 24f;
    const float MAX_DT    = 0.05f;
    const int   MAX_ENEMY = 150;
    const float HUD_Z = 7f, FOV = 46f;

    enum State { Playing, LevelUp, Over }
    State state = State.Playing;

    // ---------------------------------------------------------------- entities
    class Enemy
    {
        public Transform tr; public int type; public float hp, maxhp, r, speed, dmg, xp;
        public float flash; public float spin; public Vector3 baseScale; public float bob;
    }
    class Orb   { public Transform tr; public float value; public float bob; }
    class Shock { public Transform tr; public Material mat; public float age, life, maxR; public Color col; }

    readonly List<Enemy> enemies = new List<Enemy>();
    readonly List<Orb>   orbs    = new List<Orb>();
    readonly List<Shock> shocks  = new List<Shock>();

    // ---------------------------------------------------------------- scene refs
    Transform player, playerVisual, coreGlow, fieldRoot, accretion, wellRing, crushRing;
    Renderer coreGlowR;
    Transform cam; Camera camComp;
    TextMesh hudScore, hudStat, comboText, banner, dbg, card0, card1, card2, cardHint, hint;
    Transform hpBack, hpFill, xpBack, xpFill, chgBack, chgFill, flashQuad, dimPanel;
    Material enemyMat0, enemyMat1, enemyMat2, orbMat, wellMat, crushMat, coreMat, accMat;
    Mesh unitRing;

    // ---------------------------------------------------------------- run state
    float runTime;
    int score, best, kills, level;
    float hp = 100f, maxHP = 100f;
    float xp, xpNeed = 6f;

    // gravity-well build
    float wellR = 8.0f;          // pull radius
    float pullStr = 7.5f;        // inward acceleration inside well
    float swirl = 3.2f;          // tangential spin (accretion look)
    float crushR = 2.3f;         // grind band radius
    float crushDps = 17f;        // grind damage / sec
    float chargeGain = 1.0f;     // charge fill multiplier
    float novaR = 5.6f;          // collapse blast radius
    float novaDmg = 46f;         // collapse damage
    float knockback = 6f;        // collapse shove on survivors
    float moveSpeed = MOVE_BASE, pickupR = 2.8f;

    float charge;                // 0..1 -> auto collapse at 1
    int   collapses;

    // combo / overload
    int combo; float comboTimer; bool overload; float comboFlash;

    // spawn director
    float spawnTimer, spawnInterval = 1.05f;

    // input (floating joystick)
    bool ptrDown, ptrWasDown; Vector2 ptrStart, ptrCur; Vector3 lastMoveDir = Vector3.forward;
    int  prevTouches;
    bool attract = true; float attractTimer; Vector3 attractDir = Vector3.forward;

    // level-up draft
    int[] draft = new int[3];
    float lvAutoTimer;

    // camera follow
    Vector3 camVel;

    // hud layout
    float halfH = 6f, halfW = 9f, hudScale = 1f;
    float xpY, xpW, xpH, chgY, hpY, hpW, hpH;

    bool showDbg; float fps; float damageFlash;

    struct Up { public string name, desc; public System.Func<bool> avail; public System.Action apply; }
    List<Up> ups;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);

        best = PlayerPrefs.GetInt("singularity_best", 0);
        unitRing = RingMesh(0.93f, 1.0f, 72);

        BuildEnvironment();
        BuildArena();
        BuildMaterials();
        BuildPlayer();
        BuildCamera();
        BuildHud();
        BuildUpgrades();
        ResetRun();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.4f, bool emissive = false, float emi = 0.7f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    void BuildMaterials()
    {
        // cold void + warm swarm = high-contrast readability
        enemyMat0 = Mat(new Color(1f, 0.55f, 0.15f), 0.0f, 0.35f, true, 0.85f);   // grunt  (amber)
        enemyMat1 = Mat(new Color(1f, 0.30f, 0.22f), 0.0f, 0.4f, true, 0.9f);     // darter (red)
        enemyMat2 = Mat(new Color(0.95f, 0.12f, 0.30f), 0.1f, 0.4f, true, 0.85f); // brute  (crimson)
        orbMat    = Mat(new Color(0.35f, 1f, 0.85f), 0f, 0.85f, true, 1.3f);      // xp orb (teal glow)
        wellMat   = Mat(new Color(0.45f, 0.55f, 1f), 0f, 0.6f, true, 1.0f);       // well boundary (blue)
        crushMat  = Mat(new Color(0.7f, 0.9f, 1f), 0f, 0.7f, true, 1.7f);         // crush ring (bright cyan)
        coreMat   = Mat(new Color(0.85f, 0.9f, 1f), 0.2f, 0.9f, true, 1.6f);      // singularity core
        accMat    = Mat(new Color(0.7f, 0.4f, 1f), 0.3f, 0.8f, true, 1.2f);       // accretion disk (violet)
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.82f, 0.85f, 1f);
        sun.intensity = 0.95f;
        sun.transform.rotation = Quaternion.Euler(60f, 20f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.18f, 0.20f, 0.40f);
        RenderSettings.ambientEquatorColor = new Color(0.10f, 0.11f, 0.24f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.03f, 0.09f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.02f, 0.02f, 0.07f);
        RenderSettings.fogStartDistance = 26f;
        RenderSettings.fogEndDistance = 64f;
    }

    void BuildArena()
    {
        var grid = MakeGridTex();
        var floor = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(floor); floor.name = "Floor";
        floor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        floor.transform.localScale = Vector3.one * (ARENA_R * 2.3f);
        var fm = Mat(new Color(0.05f, 0.05f, 0.11f), 0f, 0.2f, true, 1f);
        if (fm.HasProperty("_BaseMap")) fm.SetTexture("_BaseMap", grid);
        if (fm.HasProperty("_MainTex")) fm.SetTexture("_MainTex", grid);
        fm.mainTextureScale = new Vector2(ARENA_R * 0.55f, ARENA_R * 0.55f);
        if (fm.HasProperty("_EmissionMap")) fm.SetTexture("_EmissionMap", grid);
        if (fm.HasProperty("_EmissionColor")) fm.SetColor("_EmissionColor", new Color(0.30f, 0.22f, 0.55f));
        floor.GetComponent<Renderer>().sharedMaterial = fm;

        var ring = new GameObject("Boundary");
        ring.AddComponent<MeshFilter>().sharedMesh = RingMesh(ARENA_R - 0.6f, ARENA_R + 0.8f, 96);
        ring.AddComponent<MeshRenderer>().sharedMaterial = Mat(new Color(0.6f, 0.35f, 1f), 0f, 0.7f, true, 1.7f);
        ring.transform.position = new Vector3(0f, 0.04f, 0f);
        var ring2 = new GameObject("Boundary2");
        ring2.AddComponent<MeshFilter>().sharedMesh = RingMesh(ARENA_R - 3f, ARENA_R - 2.7f, 96);
        ring2.AddComponent<MeshRenderer>().sharedMaterial = Mat(new Color(0.35f, 0.25f, 0.6f), 0f, 0.6f, true, 0.8f);
        ring2.transform.position = new Vector3(0f, 0.03f, 0f);
    }

    static Texture2D MakeGridTex()
    {
        int S = 128; var t = new Texture2D(S, S);
        var bg = new Color(0.045f, 0.045f, 0.10f);
        var line = new Color(0.32f, 0.24f, 0.55f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                bool g = (x == 0 || y == 0 || x == 1 || y == 1);
                t.SetPixel(x, y, g ? line : bg);
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Repeat; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Mesh RingMesh(float inner, float outer, int seg)
    {
        var v = new Vector3[seg * 2]; var tri = new int[seg * 6];
        for (int i = 0; i < seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg, c = Mathf.Cos(a), s = Mathf.Sin(a);
            v[i * 2]     = new Vector3(c * outer, 0f, s * outer);
            v[i * 2 + 1] = new Vector3(c * inner, 0f, s * inner);
        }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = ((i + 1) % seg) * 2, t = i * 6;
            tri[t] = a; tri[t + 1] = a + 1; tri[t + 2] = b;
            tri[t + 3] = b; tri[t + 4] = a + 1; tri[t + 5] = b + 1;
        }
        var m = new Mesh(); m.vertices = v; m.triangles = tri; m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    Transform MakeRing(Material mat, float y)
    {
        var g = new GameObject("Ring");
        g.AddComponent<MeshFilter>().sharedMesh = unitRing;
        g.AddComponent<MeshRenderer>().sharedMaterial = mat;
        g.transform.position = new Vector3(0f, y, 0f);
        return g.transform;
    }

    // ===================================================================== player
    void BuildPlayer()
    {
        player = new GameObject("Player").transform;
        playerVisual = new GameObject("PlayerVisual").transform;
        playerVisual.SetParent(player, false);

        // bright singularity core
        var core = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        NoCollide(core); core.transform.SetParent(playerVisual, false);
        core.transform.localScale = Vector3.one * 0.9f;
        core.GetComponent<Renderer>().sharedMaterial = coreMat;
        coreGlow = core.transform; coreGlowR = core.GetComponent<Renderer>();

        // dark inner event-horizon dot (contrast)
        var dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        NoCollide(dot); dot.transform.SetParent(playerVisual, false);
        dot.transform.localScale = Vector3.one * 0.5f;
        dot.transform.localPosition = new Vector3(0f, 0.02f, 0f);
        dot.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.02f, 0.02f, 0.06f), 0.4f, 0.9f);

        player.position = new Vector3(0f, 0.55f, 0f);

        // gravity field visuals: parented to a root that only follows player POSITION
        fieldRoot = new GameObject("FieldRoot").transform;
        accretion = MakeRing(accMat, 0.06f); accretion.SetParent(fieldRoot, false);
        crushRing = MakeRing(crushMat, 0.05f); crushRing.SetParent(fieldRoot, false);
        wellRing  = MakeRing(wellMat, 0.04f);  wellRing.SetParent(fieldRoot, false);
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.015f, 0.015f, 0.05f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 120f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 20f, -12f);
        cam.rotation = Quaternion.Euler(58f, 0f, 0f);
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align = TextAlignment.Center)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor;
        t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, float emi)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = Mat(c, 0f, 0.5f, true, emi);
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudStat  = MakeText(0.060f, new Color(0.85f, 0.9f, 1f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText = MakeText(0.14f, new Color(0.6f, 0.9f, 1f), TextAnchor.MiddleCenter);
        banner   = MakeText(0.13f, Color.white, TextAnchor.MiddleCenter);
        hint     = MakeText(0.05f, new Color(0.75f, 0.8f, 1f), TextAnchor.MiddleCenter);
        dbg      = MakeText(0.040f, new Color(0.7f, 0.85f, 1f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        card0 = MakeText(0.055f, Color.white, TextAnchor.MiddleCenter);
        card1 = MakeText(0.055f, Color.white, TextAnchor.MiddleCenter);
        card2 = MakeText(0.055f, Color.white, TextAnchor.MiddleCenter);
        cardHint = MakeText(0.06f, new Color(0.9f, 0.95f, 1f), TextAnchor.MiddleCenter);

        hpBack  = MakeBar(new Color(0.2f, 0.04f, 0.08f), 0.2f);
        hpFill  = MakeBar(new Color(1f, 0.3f, 0.4f), 0.7f);
        xpBack  = MakeBar(new Color(0.05f, 0.14f, 0.12f), 0.2f);
        xpFill  = MakeBar(new Color(0.35f, 1f, 0.85f), 0.7f);
        chgBack = MakeBar(new Color(0.06f, 0.09f, 0.2f), 0.2f);
        chgFill = MakeBar(new Color(0.55f, 0.8f, 1f), 0.9f);

        var f = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(f);
        var fsh = Shader.Find("Sprites/Default"); if (fsh == null) fsh = Shader.Find("Unlit/Transparent");
        f.GetComponent<Renderer>().sharedMaterial = new Material(fsh) { color = new Color(1f, 0.12f, 0.16f, 0f) };
        f.transform.SetParent(cam, false);
        f.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        f.transform.localScale = new Vector3(90f, 60f, 1f);
        flashQuad = f.transform; SetAlpha(flashQuad, 0f);

        var dp = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(dp);
        var dsh = Shader.Find("Sprites/Default"); if (dsh == null) dsh = Shader.Find("Unlit/Transparent");
        dp.GetComponent<Renderer>().sharedMaterial = new Material(dsh) { color = new Color(0.02f, 0.02f, 0.06f, 0f) };
        dp.transform.SetParent(cam, false);
        dp.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.0f);
        dp.transform.localScale = new Vector3(90f, 60f, 1f);
        dimPanel = dp.transform;

        comboText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 7.0f;
        hudScale = Mathf.Clamp(halfW / REF, 0.34f, 1.25f);
        float ix = halfW * 0.95f;

        xpW = halfW * 1.94f; xpH = halfH * 0.028f; xpY = halfH * 0.965f;
        PlaceBar(xpBack, 0f, xpY, xpW, xpH);
        // charge strip just under the xp strip
        chgY = halfH * 0.905f;
        PlaceBar(chgBack, 0f, chgY, xpW * 0.66f, xpH * 0.9f);
        hpW = halfW * 1.5f;  hpH = halfH * 0.038f; hpY = -halfH * 0.955f;
        PlaceBar(hpBack, 0f, hpY, hpW, hpH);

        float topY = halfH * 0.80f;
        hudScore.transform.localPosition = new Vector3(-ix, topY, HUD_Z); hudScore.characterSize = 0.080f * hudScale;
        hudStat.transform.localPosition  = new Vector3( ix, topY, HUD_Z); hudStat.characterSize  = 0.056f * hudScale;
        dbg.transform.localPosition      = new Vector3(-ix, -halfH * 0.42f, HUD_Z); dbg.characterSize = 0.040f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, halfH * 0.44f, HUD_Z);
        bool portrait = aspect < 0.95f;
        // game-over shows a tall 7-line block: center it so nothing clips the top edge.
        float bannerY = (state == State.Over) ? 0f : halfH * 0.16f;
        banner.transform.localPosition    = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = 0.095f * hudScale * (portrait ? 0.82f : 1f);
        hint.transform.localPosition       = new Vector3(0f, -halfH * 0.34f, HUD_Z); hint.characterSize = 0.05f * hudScale * (portrait ? 0.82f : 1f);

        if (portrait)
        {
            card0.transform.localPosition = new Vector3(0f, halfH * 0.30f, HUD_Z);
            card1.transform.localPosition = new Vector3(0f, halfH * 0.02f, HUD_Z);
            card2.transform.localPosition = new Vector3(0f, -halfH * 0.26f, HUD_Z);
        }
        else
        {
            card0.transform.localPosition = new Vector3(-halfW * 0.62f, halfH * 0.04f, HUD_Z);
            card1.transform.localPosition = new Vector3(0f, halfH * 0.04f, HUD_Z);
            card2.transform.localPosition = new Vector3( halfW * 0.62f, halfH * 0.04f, HUD_Z);
        }
        cardHint.transform.localPosition = new Vector3(0f, -halfH * 0.6f, HUD_Z); cardHint.characterSize = 0.052f * hudScale;
        float cs = (portrait ? 0.044f : 0.05f) * hudScale;
        card0.characterSize = cs; card1.characterSize = cs; card2.characterSize = cs;
    }

    void PlaceBar(Transform b, float cx, float cy, float w, float h)
    {
        b.localPosition = new Vector3(cx, cy, HUD_Z);
        b.localScale = new Vector3(w, h, 1f);
    }

    void RefreshBars()
    {
        float hpFrac = Mathf.Clamp01(hp / maxHP);
        float xpFrac = Mathf.Clamp01(xp / xpNeed);
        float chFrac = Mathf.Clamp01(charge);
        hpFill.localScale = new Vector3(hpW * hpFrac, hpH * 0.85f, 1f);
        hpFill.localPosition = new Vector3(-hpW * 0.5f + hpW * hpFrac * 0.5f, hpY, HUD_Z - 0.02f);
        xpFill.localScale = new Vector3(xpW * xpFrac, xpH * 0.85f, 1f);
        xpFill.localPosition = new Vector3(-xpW * 0.5f + xpW * xpFrac * 0.5f, xpY, HUD_Z - 0.02f);
        float cw = xpW * 0.66f;
        chgFill.localScale = new Vector3(cw * chFrac, xpH * 0.9f * 0.85f, 1f);
        chgFill.localPosition = new Vector3(-cw * 0.5f + cw * chFrac * 0.5f, chgY, HUD_Z - 0.02f);
        var cc = chgFill.GetComponent<Renderer>().sharedMaterial;
        Color hot = charge >= 0.999f ? new Color(1f, 1f, 1f) : Color.Lerp(new Color(0.4f, 0.6f, 1f), new Color(0.8f, 1f, 1f), chFrac);
        cc.SetColor("_BaseColor", hot); cc.SetColor("_Color", hot);
        if (cc.HasProperty("_EmissionColor")) cc.SetColor("_EmissionColor", hot * (0.9f + chFrac));
    }

    void SetAlpha(Transform t, float a)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = a; r.sharedMaterial.color = c;
    }

    // ===================================================================== upgrades
    void BuildUpgrades()
    {
        ups = new List<Up>
        {
            new Up{ name="WIDE WELL",  desc="+1.4 pull radius", avail=()=>wellR<16f,
                    apply=()=>wellR+=1.4f },
            new Up{ name="DEEP GRAVITY", desc="+35% pull force", avail=()=>pullStr<26f,
                    apply=()=>pullStr*=1.35f },
            new Up{ name="COMPRESSOR", desc="+40% grind damage", avail=()=>crushDps<90f,
                    apply=()=>crushDps*=1.4f },
            new Up{ name="OVERCHARGE", desc="+30% charge rate", avail=()=>chargeGain<3.2f,
                    apply=()=>chargeGain*=1.3f },
            new Up{ name="WIDE NOVA",  desc="+1.3 blast radius", avail=()=>novaR<13f,
                    apply=()=>novaR+=1.3f },
            new Up{ name="HEAVY NOVA", desc="+45% blast damage", avail=()=>true,
                    apply=()=>novaDmg*=1.45f },
            new Up{ name="EVENT HORIZON", desc="+50% XP magnet", avail=()=>pickupR<13f,
                    apply=()=>pickupR*=1.5f },
            new Up{ name="MASS DRIVER", desc="+1.4 move speed", avail=()=>moveSpeed<17f,
                    apply=()=>moveSpeed+=1.4f },
            new Up{ name="REINFORCE",  desc="+25 max HP, heal", avail=()=>true,
                    apply=()=>{ maxHP+=25f; hp=Mathf.Min(maxHP,hp+35f); } },
        };
    }

    // ===================================================================== run reset
    void ResetRun()
    {
        foreach (var e in enemies) if (e.tr) Destroy(e.tr.gameObject); enemies.Clear();
        foreach (var o in orbs) if (o.tr) Destroy(o.tr.gameObject); orbs.Clear();
        foreach (var s in shocks) if (s.tr) Destroy(s.tr.gameObject); shocks.Clear();

        state = State.Playing;
        runTime = 0f; score = 0; kills = 0; level = 1;
        maxHP = 100f; hp = 100f; xp = 0f; xpNeed = 6f;
        wellR = 8.0f; pullStr = 7.5f; swirl = 3.2f; crushR = 2.3f; crushDps = 17f;
        chargeGain = 1.0f; novaR = 5.6f; novaDmg = 46f; knockback = 6f;
        moveSpeed = MOVE_BASE; pickupR = 2.8f;
        charge = 0f; collapses = 0;
        combo = 0; comboTimer = 0f; overload = false; comboFlash = 0f;
        spawnTimer = 0.6f; spawnInterval = 1.05f;
        player.position = new Vector3(0f, 0.55f, 0f);
        cam.position = new Vector3(0f, 20f, -12f);
        attract = true; attractTimer = 0f;
        SetAlpha(flashQuad, 0f); damageFlash = 0f;
        comboText.text = ""; banner.text = "";
        hint.text = "DRAG to move  ·  herd the swarm into the WELL  ·  it COLLAPSES when charged";
        hint.gameObject.SetActive(true);
        hudScore.gameObject.SetActive(true); hudStat.gameObject.SetActive(true);
        SetCards(false);
        RefreshHud();
    }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadPointer();

        if (state == State.Playing) UpdatePlaying(dt);
        else if (state == State.LevelUp) UpdateLevelUp();
        else if (state == State.Over) UpdateOver();

        UpdateCamera(dt);
        UpdateFieldVisuals(dt);
        UpdateShocks(dt);
        UpdateVisualFx(dt);
        ptrWasDown = ptrDown;
        prevTouches = Input.touchCount;
    }

    // ---------------------------------------------------------------- input
    void ReadPointer()
    {
        ptrDown = false; ptrCur = Vector2.zero;
        if (Input.touchCount > 0)
        {
            var t = Input.GetTouch(0);
            ptrDown = t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled;
            ptrCur = t.position;
        }
        else if (Input.GetMouseButton(0))
        {
            ptrDown = true; ptrCur = (Vector2)Input.mousePosition;
        }
        else if (Input.GetMouseButtonUp(0))
        {
            ptrCur = (Vector2)Input.mousePosition;
        }
        if (ptrDown && !ptrWasDown) ptrStart = ptrCur;
    }

    Vector3 MoveInput()
    {
        float kx = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) ? 1f : 0f)
                 - (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
        float kz = (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) ? 1f : 0f)
                 - (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
        Vector3 kv = new Vector3(kx, 0f, kz);
        if (kv.sqrMagnitude > 0.01f) { attract = false; return Vector3.ClampMagnitude(kv, 1f); }

        if (ptrDown)
        {
            Vector2 d = ptrCur - ptrStart;
            float ref0 = Mathf.Min(Screen.width, Screen.height) * 0.18f;
            Vector3 v = new Vector3(d.x, 0f, d.y) / Mathf.Max(1f, ref0);
            if (v.sqrMagnitude > 0.0009f) { attract = false; return Vector3.ClampMagnitude(v, 1f); }
        }
        return Vector3.zero;
    }

    // manual early-collapse: Space (desktop) or a second simultaneous touch (mobile). Optional —
    // the well auto-collapses at full charge regardless, so play is complete with one finger.
    bool CollapseInput()
    {
        if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.J) || Input.GetKeyDown(KeyCode.K))
            return true;
        if (Input.touchCount >= 2 && prevTouches < 2) return true;
        return false;
    }

    // ---------------------------------------------------------------- playing
    void UpdatePlaying(float dt)
    {
        runTime += dt;
        if (runTime > 1.2f && hint.gameObject.activeSelf) hint.gameObject.SetActive(false);

        Vector3 mv = MoveInput();
        if (attract) mv = AttractMove(dt);
        if (mv.sqrMagnitude > 0.0001f)
        {
            player.position += mv * moveSpeed * dt;
            lastMoveDir = mv.normalized;
            Vector3 p = player.position; p.y = 0.55f;
            Vector2 fl = new Vector2(p.x, p.z);
            if (fl.magnitude > ARENA_R - 1.2f) { fl = fl.normalized * (ARENA_R - 1.2f); p.x = fl.x; p.z = fl.y; }
            player.position = p;
        }

        UpdateEnemies(dt);      // pull + grind + charge + contact damage
        UpdateOrbs(dt);
        SpawnDirector(dt);

        // manual collapse (needs a little charge so it isn't a no-op)
        if (CollapseInput() && charge >= 0.35f) Collapse();

        if (comboTimer > 0f) { comboTimer -= dt; if (comboTimer <= 0f) { combo = 0; overload = false; } }
        overload = combo >= 12;

        RefreshHud();
        if (hp <= 0f) GameOver();
    }

    Vector3 AttractMove(float dt)
    {
        // idle demo: roam so the swarm keeps funneling into the well; flee only when truly pressed
        attractTimer -= dt;
        if (attractTimer <= 0f) { attractTimer = Random.Range(0.7f, 1.5f); attractDir = Random.insideUnitSphere; attractDir.y = 0f; }
        Vector3 dir = attractDir.normalized * 0.8f;
        // gentle pull toward arena center so the demo stays on screen
        Vector2 fl = new Vector2(player.position.x, player.position.z);
        if (fl.magnitude > 12f) dir += new Vector3(-fl.x, 0f, -fl.y).normalized * 1.2f;
        // bail out if a brute is right on top and hp is low
        Enemy near = NearestEnemy(player.position, out float nd);
        if (near != null && nd < 2.2f && hp < 40f) dir += (player.position - near.tr.position).normalized * 2f;
        dir.y = 0f;
        return dir.sqrMagnitude > 0.001f ? Vector3.ClampMagnitude(dir, 1f) : Vector3.zero;
    }

    // ---------------------------------------------------------------- enemies + gravity
    Enemy NearestEnemy(Vector3 from, out float dist)
    {
        Enemy best = null; float bd = float.MaxValue;
        for (int i = 0; i < enemies.Count; i++)
        {
            float d = (enemies[i].tr.position - from).sqrMagnitude;
            if (d < bd) { bd = d; best = enemies[i]; }
        }
        dist = best != null ? Mathf.Sqrt(bd) : float.MaxValue;
        return best;
    }

    void SpawnDirector(float dt)
    {
        float mins = runTime / 60f;
        spawnInterval = Mathf.Max(0.16f, 0.9f - mins * 0.34f);
        int batch = 1 + Mathf.FloorToInt(mins * 2.2f);
        spawnTimer -= dt;
        if (spawnTimer <= 0f && enemies.Count < MAX_ENEMY)
        {
            spawnTimer = spawnInterval;
            for (int i = 0; i < batch && enemies.Count < MAX_ENEMY; i++) SpawnEnemy(mins);
        }
    }

    void SpawnEnemy(float mins)
    {
        int type = 0;
        float roll = Random.value;
        if (mins > 0.8f && roll < 0.34f) type = 1;
        if (mins > 1.6f && roll > 0.88f) type = 2;
        float hpScale = 1f + mins * 0.5f;

        var e = new Enemy { type = type };
        PrimitiveType shape; Material mat;
        if (type == 1)      { e.maxhp = 9f;  e.r = 0.45f; e.speed = 6.0f; e.dmg = 8f;  e.xp = 1f; shape = PrimitiveType.Sphere; mat = enemyMat1; }
        else if (type == 2) { e.maxhp = 85f; e.r = 1.05f; e.speed = 2.1f; e.dmg = 20f; e.xp = 5f; shape = PrimitiveType.Cube;   mat = enemyMat2; }
        else                { e.maxhp = 16f; e.r = 0.58f; e.speed = 3.4f; e.dmg = 9f;  e.xp = 1f; shape = PrimitiveType.Cube;   mat = enemyMat0; }
        e.maxhp *= hpScale; e.hp = e.maxhp;

        var g = GameObject.CreatePrimitive(shape);
        NoCollide(g);
        float s = e.r * 2f;
        e.baseScale = (type == 2) ? new Vector3(s, s * 0.9f, s) : new Vector3(s, s, s);
        g.transform.localScale = e.baseScale;
        g.GetComponent<Renderer>().sharedMaterial = mat;

        float a = Random.value * Mathf.PI * 2f;
        Vector3 pos = player.position + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * SPAWN_RING;
        Vector2 fl = new Vector2(pos.x, pos.z);
        if (fl.magnitude > ARENA_R - 1.5f) fl = fl.normalized * (ARENA_R - 1.5f);
        pos = new Vector3(fl.x, 0.55f + (type == 2 ? 0.2f : 0f), fl.y);
        g.transform.position = pos;
        e.tr = g.transform;
        e.spin = Random.Range(40f, 120f) * (Random.value < 0.5f ? -1f : 1f);
        e.bob = Random.value * 6f;
        enemies.Add(e);
    }

    void UpdateEnemies(float dt)
    {
        int n = enemies.Count;
        // pairwise separation so the swarm reads as a crowd, not one blob
        for (int i = 0; i < n; i++)
        {
            var a = enemies[i];
            for (int j = i + 1; j < n; j++)
            {
                var b = enemies[j];
                Vector3 d = a.tr.position - b.tr.position; d.y = 0f;
                float min = a.r + b.r; float sq = d.sqrMagnitude;
                if (sq < min * min && sq > 0.0001f)
                {
                    float dist = Mathf.Sqrt(sq);
                    Vector3 push = d * ((min - dist) / dist * 0.5f);
                    a.tr.position += push; b.tr.position -= push;
                }
            }
        }

        float effWellR = wellR * (overload ? 1.22f : 1f);
        float effPull  = pullStr * (overload ? 1.3f : 1f);
        float dmgAccum = 0f;
        float chargeAdd = 0f;

        for (int i = enemies.Count - 1; i >= 0; i--)
        {
            var e = enemies[i];
            Vector3 to = player.position - e.tr.position; to.y = 0f;
            float d = to.magnitude;
            Vector3 dir = d > 0.001f ? to / d : Vector3.forward;

            // base seek
            Vector3 step = dir * e.speed;
            // gravity well: inward pull + tangential swirl (accretion spiral), strongest near core
            if (d < effWellR)
            {
                float t = 1f - d / effWellR;               // 0 at rim -> 1 at center
                float grip = t * t;
                float mass = e.type == 2 ? 0.55f : 1f;     // brutes resist the pull
                step += dir * (effPull * grip * mass);
                Vector3 tang = new Vector3(-dir.z, 0f, dir.x);
                step += tang * (swirl * grip * mass);
            }
            e.tr.position += step * dt;

            // keep enemies from collapsing to a singular point at the exact center
            Vector3 to2 = player.position - e.tr.position; to2.y = 0f;
            float d2 = to2.magnitude;
            if (d2 < 0.55f && d2 > 0.0001f)
                e.tr.position -= (to2 / d2) * (0.55f - d2);

            // crush ring grind: chip HP + build charge
            if (d2 < crushR)
            {
                DamageEnemy(e, crushDps * dt, -dir, false);
                if (e.tr == null) continue;                 // died from grind
                float w = e.type == 2 ? 1.8f : 1f;          // brutes feed more charge
                chargeAdd += chargeGain * 0.55f * w * dt;
            }
            else if (d2 < effWellR)
                chargeAdd += chargeGain * 0.08f * dt;        // trickle from anything held in the well

            e.bob += dt * 3f;
            e.tr.rotation = Quaternion.Euler(0f, e.tr.eulerAngles.y + e.spin * dt, 0f);
            if (e.flash > 0f)
            {
                e.flash -= dt;
                e.tr.localScale = e.baseScale * (1f + Mathf.Max(0f, e.flash) * 2.2f);
            }
            else e.tr.localScale = e.baseScale;

            // contact damage to player
            float rr = e.r + PLAYER_R;
            if (d2 <= rr)
            {
                dmgAccum += e.dmg * dt;
                if (d2 > 0.001f) e.tr.position -= (to2 / d2) * (rr - d2) * 0.5f;
            }
        }

        charge = Mathf.Min(1f, charge + chargeAdd);
        if (charge >= 1f) Collapse();

        if (dmgAccum > 0f && state == State.Playing)
        {
            hp -= dmgAccum;
            damageFlash = Mathf.Min(0.4f, damageFlash + dmgAccum * 0.045f);
            if (Time.frameCount % 12 == 0) Juice.Shake(0.16f);
        }
    }

    void DamageEnemy(Enemy e, float dmg, Vector3 fromDir, bool nova)
    {
        e.hp -= dmg;
        e.flash = 0.09f;
        if (!nova) e.tr.position += fromDir * 0.05f;
        if (e.hp <= 0f) KillEnemy(e, nova);
    }

    void KillEnemy(Enemy e, bool nova)
    {
        Color c = e.type == 1 ? new Color(1f, 0.4f, 0.3f) : e.type == 2 ? new Color(1f, 0.2f, 0.35f) : new Color(1f, 0.6f, 0.2f);
        Juice.Pop(e.tr.position, c, e.type == 2 ? 16 : (nova ? 11 : 8));
        if (!nova) Juice.Blip(e.type == 2 ? 240f : 520f, 0.06f, 0.18f);
        SpawnOrb(e.tr.position, e.xp);
        kills++;
        score += e.type == 2 ? 25 : 8;
        combo++; comboTimer = 2.4f; comboFlash = 1f;
        enemies.Remove(e);
        if (e.tr) Destroy(e.tr.gameObject);
    }

    // ---------------------------------------------------------------- COLLAPSE (nova)
    void Collapse()
    {
        float r = novaR * (overload ? 1.2f : 1f);
        int killedBefore = kills;
        for (int i = enemies.Count - 1; i >= 0; i--)
        {
            var e = enemies[i];
            Vector3 to = e.tr.position - player.position; to.y = 0f;
            float d = to.magnitude;
            if (d <= r)
            {
                Vector3 push = (d > 0.001f ? to / d : Vector3.forward);
                float falloff = 1f - 0.4f * (d / r);
                DamageEnemy(e, novaDmg * falloff, push, true);
                if (e.tr != null) e.tr.position += push * knockback * 0.12f;   // shove survivors out
            }
        }
        int killed = kills - killedBefore;
        collapses++;
        score += killed * 6;                                  // collapse multi-kill bonus
        charge = 0f;

        SpawnShock(r, killed >= 6 ? new Color(1f, 0.9f, 0.6f) : new Color(0.7f, 0.95f, 1f));
        Juice.Blip(120f, 0.22f, 0.5f);
        Juice.Blip(70f, 0.3f, 0.4f);
        if (killed > 0) Juice.Score(player.position);
        Juice.Shake(Mathf.Min(0.7f, 0.28f + killed * 0.03f));
        damageFlash = Mathf.Max(damageFlash, -0.001f);        // (nova uses its own shock, no red)
        if (killed >= 8) { banner.text = "COLLAPSE x" + killed; bannerFade = 0.9f; }
    }

    float bannerFade;

    void SpawnShock(float maxR, Color col)
    {
        var g = new GameObject("Shock");
        g.AddComponent<MeshFilter>().sharedMesh = unitRing;
        var mr = g.AddComponent<MeshRenderer>();
        var m = Mat(col, 0f, 0.8f, true, 2.0f);
        mr.sharedMaterial = m;
        g.transform.position = new Vector3(player.position.x, 0.08f, player.position.z);
        g.transform.localScale = new Vector3(0.5f, 1f, 0.5f);
        shocks.Add(new Shock { tr = g.transform, mat = m, age = 0f, life = 0.42f, maxR = maxR, col = col });
    }

    void UpdateShocks(float dt)
    {
        for (int i = shocks.Count - 1; i >= 0; i--)
        {
            var s = shocks[i];
            s.age += dt;
            float k = Mathf.Clamp01(s.age / s.life);
            float rad = Mathf.Lerp(0.5f, s.maxR, k);
            s.tr.localScale = new Vector3(rad, 1f, rad);
            if (s.mat.HasProperty("_EmissionColor")) s.mat.SetColor("_EmissionColor", s.col * (2.0f * (1f - k)));
            if (s.age >= s.life) { Destroy(s.tr.gameObject); shocks.RemoveAt(i); }
        }
    }

    // ---------------------------------------------------------------- orbs / xp
    void SpawnOrb(Vector3 pos, float value)
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        NoCollide(g);
        g.transform.localScale = Vector3.one * (value >= 5f ? 0.6f : 0.38f);
        g.transform.position = new Vector3(pos.x, 0.5f, pos.z);
        g.GetComponent<Renderer>().sharedMaterial = orbMat;
        orbs.Add(new Orb { tr = g.transform, value = value, bob = Random.value * 6f });
    }

    void UpdateOrbs(float dt)
    {
        for (int i = orbs.Count - 1; i >= 0; i--)
        {
            var o = orbs[i];
            Vector3 to = player.position - o.tr.position; to.y = 0f;
            float d = to.magnitude;
            o.bob += dt * 4f;
            if (d < pickupR)
            {
                o.tr.position += to.normalized * Mathf.Max(7f, (pickupR - d) * 14f) * dt;
                if (d < 0.8f) { GainXp(o.value); Destroy(o.tr.gameObject); orbs.RemoveAt(i); continue; }
            }
            o.tr.Rotate(0f, 100f * dt, 0f);
        }
    }

    void GainXp(float v)
    {
        xp += v; score += Mathf.RoundToInt(v * 2f);
        Juice.Blip(980f, 0.04f, 0.11f);
        if (xp >= xpNeed) LevelUp();
    }

    void LevelUp()
    {
        xp -= xpNeed;
        level++;
        xpNeed = 6f + level * 4.4f;
        Juice.Score(player.position);
        Juice.Shake(0.22f);
        var pool = new List<int>();
        for (int i = 0; i < ups.Count; i++) if (ups[i].avail()) pool.Add(i);
        for (int i = pool.Count - 1; i > 0; i--) { int j = Random.Range(0, i + 1); (pool[i], pool[j]) = (pool[j], pool[i]); }
        int n = Mathf.Min(3, pool.Count);
        for (int i = 0; i < 3; i++) draft[i] = i < n ? pool[i] : -1;
        ShowCards();
        lvAutoTimer = 1.3f;
        state = State.LevelUp;
    }

    // ---------------------------------------------------------------- field visuals
    void UpdateFieldVisuals(float dt)
    {
        if (fieldRoot == null) return;
        fieldRoot.position = new Vector3(player.position.x, 0f, player.position.z);
        float pulse = 1f + Mathf.Sin(Time.time * 4f) * 0.03f;
        float effWellR = wellR * (overload ? 1.22f : 1f);
        wellRing.localScale = new Vector3(effWellR * pulse, 1f, effWellR * pulse);
        crushRing.localScale = new Vector3(crushR, 1f, crushR);
        // accretion disk grows and spins faster with charge / overload
        float acc = 1.3f + charge * 0.6f;
        accretion.localScale = new Vector3(acc, 1f, acc);
        accretion.Rotate(0f, (140f + charge * 260f + (overload ? 220f : 0f)) * dt, 0f);
        // core brightness pumps with charge
        if (coreGlowR != null)
        {
            var m = coreGlowR.sharedMaterial;
            Color baseC = overload ? new Color(1f, 0.85f, 0.7f) : new Color(0.85f, 0.9f, 1f);
            float emi = 1.2f + charge * 1.6f;
            if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", baseC * emi);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", baseC);
        }
        float cs = 0.9f * (1f + charge * 0.12f);
        coreGlow.localScale = Vector3.one * cs;
        // well ring tints toward white as charge nears full
        var wm = wellRing.GetComponent<Renderer>().sharedMaterial;
        Color wc = Color.Lerp(new Color(0.45f, 0.55f, 1f), new Color(1f, 1f, 1f), charge);
        if (wm.HasProperty("_EmissionColor")) wm.SetColor("_EmissionColor", wc * (1.0f + charge));
    }

    // ---------------------------------------------------------------- level-up modal
    void SetCards(bool on)
    {
        card0.gameObject.SetActive(on); card1.gameObject.SetActive(on);
        card2.gameObject.SetActive(on); cardHint.gameObject.SetActive(on);
        if (dimPanel) SetAlpha(dimPanel, on ? 0.62f : 0f);
    }

    void ShowCards()
    {
        SetCards(true);
        TextMesh[] cs = { card0, card1, card2 };
        for (int i = 0; i < 3; i++)
        {
            if (draft[i] >= 0) { var u = ups[draft[i]]; cs[i].text = "[" + (i + 1) + "]  " + u.name + "\n" + u.desc; }
            else cs[i].text = "";
        }
        cardHint.text = "LEVEL " + level + " UP!\ntap a card  ·  1 / 2 / 3";
        banner.text = "";
    }

    void UpdateLevelUp()
    {
        int pick = -1; bool human = false;
        if (Input.GetKeyDown(KeyCode.Alpha1) || Input.GetKeyDown(KeyCode.Keypad1)) { pick = 0; human = true; }
        else if (Input.GetKeyDown(KeyCode.Alpha2) || Input.GetKeyDown(KeyCode.Keypad2)) { pick = 1; human = true; }
        else if (Input.GetKeyDown(KeyCode.Alpha3) || Input.GetKeyDown(KeyCode.Keypad3)) { pick = 2; human = true; }
        else if (ptrDown && !ptrWasDown)
        {
            human = true;
            if (camComp != null && camComp.aspect < 0.95f)
            {
                float fy = 1f - ptrCur.y / Mathf.Max(1f, Screen.height);
                pick = fy < 0.42f ? 0 : fy < 0.57f ? 1 : 2;
            }
            else
            {
                float fx = ptrCur.x / Mathf.Max(1f, Screen.width);
                pick = fx < 0.34f ? 0 : fx < 0.67f ? 1 : 2;
            }
        }
        if (human) attract = false;
        if (pick < 0 && attract)
        {
            lvAutoTimer -= Time.deltaTime;
            if (lvAutoTimer <= 0f)
                for (int t = 0; t < 6 && pick < 0; t++) { int k = Random.Range(0, 3); if (draft[k] >= 0) pick = k; }
        }
        if (pick >= 0 && draft[pick] >= 0)
        {
            ups[draft[pick]].apply();
            Juice.Blip(900f, 0.08f, 0.3f); Juice.Blip(1350f, 0.07f, 0.22f);
            SetCards(false);
            state = State.Playing;
        }
    }

    // ---------------------------------------------------------------- game over
    void GameOver()
    {
        hp = 0f;
        state = State.Over;
        if (score > best) { best = score; PlayerPrefs.SetInt("singularity_best", best); PlayerPrefs.Save(); }
        Juice.Lose();
        hint.gameObject.SetActive(false);
        hudScore.gameObject.SetActive(false); hudStat.gameObject.SetActive(false);
        comboText.text = "";
        if (dimPanel) SetAlpha(dimPanel, 0.5f);
        banner.text = "GAME OVER\n\nTIME  " + FmtTime(runTime) + "\nLEVEL  " + level + "\nSCORE  " + score + "\nBEST  " + best + "\n\nTAP / R  to retry";
        bannerFade = 0f;
    }

    void UpdateOver()
    {
        if (Input.GetKeyDown(KeyCode.R) || (ptrDown && !ptrWasDown) || Input.GetKeyDown(KeyCode.Space))
            ResetRun();
    }

    // ---------------------------------------------------------------- camera
    void UpdateCamera(float dt)
    {
        if (camComp == null) return;
        AdjustHud();
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        float zoom = Mathf.Clamp(1.45f / aspect, 0.95f, 1.7f);
        Vector3 want = player.position + new Vector3(0f, 20f * zoom, -12f * zoom);
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camVel, 0.12f);
        cam.rotation = Quaternion.Euler(58f, 0f, 0f);
    }

    // ---------------------------------------------------------------- fx + hud text
    void UpdateVisualFx(float dt)
    {
        damageFlash = Mathf.Max(0f, damageFlash - dt * 1.6f);
        SetAlpha(flashQuad, Mathf.Clamp01(damageFlash));

        if (comboFlash > 0f) comboFlash = Mathf.Max(0f, comboFlash - dt * 2.5f);
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        if (state == State.Playing && combo >= 3)
        {
            comboText.text = (overload ? "OVERLOAD  x" : "COMBO  x") + combo;
            comboText.color = overload ? new Color(1f, 0.75f, 0.4f) : new Color(0.6f, 0.9f, 1f);
            comboText.characterSize = (0.10f + comboFlash * 0.04f) * hudScale * (portrait ? 0.62f : 1f);
        }
        else if (state == State.Playing) comboText.text = "";

        if (bannerFade > 0f && state == State.Playing)
        {
            bannerFade -= dt;
            banner.color = new Color(1f, 0.9f, 0.6f, 1f);
            banner.characterSize = 0.10f * hudScale * (portrait ? 0.62f : 1f);
            if (bannerFade <= 0f) banner.text = "";
        }

        if (coreGlow != null && playerVisual != null)
            playerVisual.localPosition = new Vector3(0f, Mathf.Sin(Time.time * 3f) * 0.05f, 0f);

        if (showDbg && dbg)
            dbg.text = string.Format("fps {0:00}  state {1}  enemies {2}  orbs {3}  shocks {4}\nlv {5} xp {6:0}/{7:0} hp {8:0}/{9:0}  charge {10:0.00}\nwellR {11:0.0} pull {12:0.0} crushDps {13:0.0} novaR {14:0.0} novaDmg {15:0.0}\ncombo {16} overload {17} collapses {18} spawnInt {19:0.00}",
                fps, state, enemies.Count, orbs.Count, shocks.Count,
                level, xp, xpNeed, hp, maxHP, charge,
                wellR, pullStr, crushDps, novaR, novaDmg,
                combo, overload, collapses, spawnInterval);

        RefreshBars();
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score + "\nLV " + level;
        if (hudStat) hudStat.text = FmtTime(runTime) + "\nKILLS " + kills + "\nBEST " + best;
    }

    static string FmtTime(float t)
    {
        int m = (int)(t / 60f), s = (int)(t % 60f);
        return string.Format("{0}:{1:00}", m, s);
    }
}
