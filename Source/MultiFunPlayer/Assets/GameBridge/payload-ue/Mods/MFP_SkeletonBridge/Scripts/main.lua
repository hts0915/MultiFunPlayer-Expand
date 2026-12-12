-- MultiFunPlayer Unreal Engine 4/5 Real-Time 3D Skeleton Bridge (UE4SS Mod)
-- Communicates via local Named Pipes to MultiFunPlayer.GameBridge.UE.dll -> UDP 127.0.0.1:8910/8911.
-- Zero game-directory pollution; speaks the exact same JSON protocol as the Unity Mono/IL2CPP bridges.

local UEHelpers = require("UEHelpers")

local MAX_TOTAL_BONES = 700
local MAX_BONES_PER_ACTOR = 90
local MAX_UDP_PAYLOAD = 54000
local AXIS_NAMES = { "L0", "L1", "L2", "R0", "R1", "R2" }

local pipeTxPath = "\\\\.\\pipe\\MFP_UE_TX"
local pipeRxPath = "\\\\.\\pipe\\MFP_UE_RX"
local pidNum = 0
local gameTitle = "UnrealGame"
local pipeErrLogged = false

local txPipe = nil
local rxPipe = nil

local clientW = 1920
local clientH = 1080
local nowMs = 0
local clockBaseMs = -1

local reportIntervalMs = 16
local sampleIntervalMs = 8
local nextPollMs = 0
local nextScanMs = 0
local nextReportMs = 0
local lastReportMs = 0
local nextSampleMs = 0

local rigSeq = 0
local nextOrder = 1
local lastLoggedSig = ""
local diagLogged = false
local nextMotionDiagMs = 0
local currentScene = ""
local gameplayStaticsCache = nil
-- Auto-detected fastest projection path: nil (probe) | "pc" | "gs" | "cam"
local cachedProjMode = nil
local cachedProjModeResetMs = 0
-- Auto-detected fastest bone reader: nil (probe) | "socket" | "bone" | "xform"
local cachedBoneMode = nil

-- Enrolled skeletal meshes & bone states
local enrolledMeshes = {}
local bonesByKey = {}
local bonesByOrder = {}
local boneOrderList = {}
local lastPosByKey = {}
local picks = {}

local function ConnectPipes()
    if txPipe and rxPipe then return true end
    local ok1, f1, err1 = pcall(io.open, pipeTxPath, "wb")
    if not ok1 or not f1 then
        if not pipeErrLogged then
            pipeErrLogged = true
            print("[MFP_SkeletonBridge] Failed to open TX pipe: " .. tostring(err1 or f1))
        end
        return false
    end
    local ok2, f2, err2 = pcall(io.open, pipeRxPath, "rb")
    if not ok2 or not f2 then
        pcall(function() f1:close() end)
        if not pipeErrLogged then
            pipeErrLogged = true
            print("[MFP_SkeletonBridge] Failed to open RX pipe: " .. tostring(err2 or f2))
        end
        return false
    end
    txPipe = f1
    rxPipe = f2
    pipeErrLogged = false
    print("[MFP_SkeletonBridge] Connected to native UDP transport pipes.")
    return true
end

local function LogBridge(msg)
    if not txPipe then return end
    pcall(function()
        txPipe:write("L " .. tostring(msg):gsub("[\r\n]", " ") .. "\n")
        txPipe:flush()
    end)
end

local function SendJson(jsonStr)
    if not txPipe then return end
    local ok = pcall(function()
        txPipe:write("S " .. jsonStr .. "\n")
        txPipe:flush()
    end)
    if not ok then
        txPipe = nil
        rxPipe = nil
    end
end

local function JsonEscape(s)
    if not s then return "" end
    return tostring(s)
        :gsub("\\", "\\\\")
        :gsub("\"", "\\\"")
        :gsub("\n", "\\n")
        :gsub("\r", "\\r")
        :gsub("\t", "\\t")
end

local function TryGetJsonString(json, key)
    local pat = '"' .. key .. '"%s*:%s*"([^"]*)"'
    return json:match(pat)
end

local function TryGetJsonNumber(json, key)
    local pat = '"' .. key .. '"%s*:%s*([%-]?%d+%.?%d*)'
    local v = json:match(pat)
    return v and tonumber(v) or nil
end

local function IsLowPriorityMicroBone(nameLower)
    return nameLower:find("eyelash", 1, true)
        or nameLower:find("eyelid", 1, true)
        or nameLower:find("brow", 1, true)
        or nameLower:find("tooth", 1, true)
        or nameLower:find("teeth", 1, true)
        or nameLower:find("tongue", 1, true)
        or nameLower:find("cheek", 1, true)
        or nameLower:find("nostril", 1, true)
        or nameLower:find("ear", 1, true)
        or nameLower:find("hair", 1, true)
        or nameLower:find("ponytail", 1, true)
        or nameLower:find("bangs", 1, true)
        or nameLower:find("skirt", 1, true)
        or nameLower:find("cloth", 1, true)
        or nameLower:find("ribbon", 1, true)
        or nameLower:find("cape", 1, true)
        or nameLower:find("metacarpal", 1, true)
        or nameLower:find("pinky", 1, true)
        or nameLower:find("ring_", 1, true)
        or nameLower:find("middle_", 1, true)
        or nameLower:find("index_", 1, true)
        or nameLower:find("thumb_", 1, true)
        or nameLower:find("finger", 1, true)
        or nameLower:find("toe", 1, true)
        or nameLower:find("twist", 1, true)
        or nameLower:find("ik_", 1, true)
        or nameLower:find("_ik", 1, true)
        or nameLower:find("corrective", 1, true)
        or nameLower:find("facial", 1, true)
        or nameLower:find("jaw", 1, true)
        or nameLower:find("lip", 1, true)
        or nameLower:find("eye_", 1, true)
        or nameLower:find("_eye", 1, true)
end

local function CleanActorName(raw)
    if not raw or raw == "" then return "Actor" end
    local short = raw:match("([^%./:]+)$") or raw
    short = short:gsub("_C_%d+$", "")
    short = short:gsub("_%d%d%d%d%d+$", "")
    return short
end

local function IsIgnoredObjectName(fullName)
    if not fullName or fullName == "" then return true end
    return fullName:find("Default__", 1, true) ~= nil
        or fullName:find("GEN_VARIABLE", 1, true) ~= nil
        or fullName:find("Archetype", 1, true) ~= nil
        or fullName:find("ExpiredSpawnable", 1, true) ~= nil
        or fullName:find("TRASH_", 1, true) ~= nil
end

-- Find a REAL live PlayerController (never Default__PlayerController CDO!)
local function SafeGetPlayerController()
    local ok, bestPc = pcall(function()
        local list = FindAllOf("PlayerController")
        if not list then return nil end
        local fallback = nil
        for _, c in ipairs(list) do
            if c and c:IsValid() then
                local fn = c:GetFullName() or ""
                if not IsIgnoredObjectName(fn) then
                    local hasCam = false
                    pcall(function()
                        local pcm = c.PlayerCameraManager
                        if pcm and pcm:IsValid() then hasCam = true end
                    end)
                    if hasCam then
                        return c
                    end
                    if not fallback then fallback = c end
                end
            end
        end
        return fallback
    end)
    return (ok and bestPc) or nil
end

local function SafeGetGameplayStatics()
    if gameplayStaticsCache then
        local ok, v = pcall(function() return gameplayStaticsCache:IsValid() end)
        if ok and v then return gameplayStaticsCache end
        gameplayStaticsCache = nil
    end
    pcall(function()
        local gs = StaticFindObject("/Script/Engine.Default__GameplayStatics")
        if gs and gs:IsValid() then
            gameplayStaticsCache = gs
        end
    end)
    return gameplayStaticsCache
end

local function SafeGetSceneName(pc)
    local ok, name = pcall(function()
        if pc and pc:IsValid() then
            local w = pc:GetWorld()
            if w and w:IsValid() then
                local full = w:GetFullName() or ""
                local s = full:match("([^%./:]+)$")
                if s and s ~= "" then return s end
            end
        end
        local world = UEHelpers.GetWorld()
        if world and world:IsValid() then
            local full = world:GetFullName() or ""
            local s = full:match("([^%./:]+)$")
            if s and s ~= "" then return s end
        end
        return ""
    end)
    return (ok and name) or ""
end

local function SafeGetViewportSize(pc)
    local w, h = clientW, clientH
    if pc and pc:IsValid() then
        pcall(function()
            local outX = {}
            local outY = {}
            pc:GetViewportSize(outX, outY)
            local vx = tonumber(outX.SizeX or outX[1] or 0) or 0
            local vy = tonumber(outY.SizeY or outY[1] or 0) or 0
            if vx > 100 and vy > 100 then
                w = vx
                h = vy
            end
        end)
    end
    return w, h
end

local function BuildCameraSnapshot(pc, sw, sh)
    if not pc or not pc:IsValid() or sw <= 1 or sh <= 1 then return nil end
    local ok, cam = pcall(function()
        local pcm = pc.PlayerCameraManager
        if not pcm or not pcm:IsValid() then return nil end
        local loc = pcm:GetCameraLocation()
        local rot = pcm:GetCameraRotation()
        local fov = pcm:GetFOVAngle()
        if not loc or not rot or type(fov) ~= "number" or fov <= 1.0 or fov >= 179.0 then
            return nil
        end
        local deg2rad = math.pi / 180.0
        local sp = math.sin(rot.Pitch * deg2rad)
        local cp = math.cos(rot.Pitch * deg2rad)
        local sy = math.sin(rot.Yaw * deg2rad)
        local cy = math.cos(rot.Yaw * deg2rad)
        local sr = math.sin(rot.Roll * deg2rad)
        local cr = math.cos(rot.Roll * deg2rad)

        local fx, fy, fz = cp * cy, cp * sy, sp
        local rx = sr * sp * cy - cr * sy
        local ry = sr * sp * sy + cr * cy
        local rz = -sr * cp
        local ux = -(cr * sp * cy + sr * sy)
        local uy = cy * sr - cr * sp * sy
        local uz = cr * cp

        local tanHalfFovX = math.tan(fov * 0.5 * deg2rad)
        local aspect = sw / sh
        return {
            lx = loc.X, ly = loc.Y, lz = loc.Z,
            fx = fx, fy = fy, fz = fz,
            rx = rx, ry = ry, rz = rz,
            ux = ux, uy = uy, uz = uz,
            tanHalfFovX = tanHalfFovX,
            tanHalfFovY = tanHalfFovX / aspect,
        }
    end)
    return (ok and cam) or nil
end

local function ProjectWithCameraMath(cam, wx, wy, wz)
    if not cam then return false, 0.0, 0.0 end
    local dx = wx - cam.lx
    local dy = wy - cam.ly
    local dz = wz - cam.lz
    local depth = dx * cam.fx + dy * cam.fy + dz * cam.fz
    if depth <= 1.0 then return false, 0.0, 0.0 end
    local right = dx * cam.rx + dy * cam.ry + dz * cam.rz
    local up = dx * cam.ux + dy * cam.uy + dz * cam.uz
    local nx = 0.5 + 0.5 * (right / (depth * cam.tanHalfFovX))
    local ny = 0.5 - 0.5 * (up / (depth * cam.tanHalfFovY))
    if nx ~= nx or ny ~= ny then return false, 0.0, 0.0 end
    local vis = (nx >= -0.05 and nx <= 1.05 and ny >= -0.05 and ny <= 1.05)
    return vis, nx, ny
end

local function TryPcProject(pc, wx, wy, wz, sw, sh)
    if not pc or not pc:IsValid() then return nil end
    local ok, vis, nx, ny = pcall(function()
        local outScreen = {}
        local vec = { X = wx, Y = wy, Z = wz }
        local res = pc:ProjectWorldLocationToScreen(vec, outScreen, false)
        if not res then return nil end
        local sx = outScreen.X or (outScreen.ScreenLocation and outScreen.ScreenLocation.X)
        local sy = outScreen.Y or (outScreen.ScreenLocation and outScreen.ScreenLocation.Y)
        if type(sx) ~= "number" or type(sy) ~= "number" or sx ~= sx or sy ~= sy then return nil end
        local px = sx / sw
        local py = sy / sh
        return (px >= -0.05 and px <= 1.05 and py >= -0.05 and py <= 1.05), px, py
    end)
    if ok and vis ~= nil then return vis, nx, ny end
    return nil
end

local function TryGsProject(pc, wx, wy, wz, sw, sh)
    local gs = SafeGetGameplayStatics()
    if not gs or not pc or not pc:IsValid() then return nil end
    local ok, vis, nx, ny = pcall(function()
        local outScreen = {}
        local vec = { X = wx, Y = wy, Z = wz }
        local res = gs:ProjectWorldToScreen(pc, vec, outScreen, false)
        if not res then return nil end
        local sx = outScreen.X or (outScreen.ScreenPosition and outScreen.ScreenPosition.X)
        local sy = outScreen.Y or (outScreen.ScreenPosition and outScreen.ScreenPosition.Y)
        if type(sx) ~= "number" or type(sy) ~= "number" or sx ~= sx or sy ~= sy then return nil end
        local px = sx / sw
        local py = sy / sh
        return (px >= -0.05 and px <= 1.05 and py >= -0.05 and py <= 1.05), px, py
    end)
    if ok and vis ~= nil then return vis, nx, ny end
    return nil
end

local function EnsureCam(pc, camRef, sw, sh)
    if not camRef.built then
        camRef.built = true
        camRef.cam = BuildCameraSnapshot(pc, sw, sh)
    end
    return camRef.cam
end

local function ProjectToScreen(pc, camRef, wx, wy, wz, sw, sh)
    if sw <= 1 or sh <= 1 then return false, 0.0, 0.0 end

    -- Fast path: use cached winning projection mode (zero wasted failed UFunction calls per bone!)
    if cachedProjMode == "cam" then
        local cam = EnsureCam(pc, camRef, sw, sh)
        if cam then return ProjectWithCameraMath(cam, wx, wy, wz) end
    elseif cachedProjMode == "pc" then
        local vis, nx, ny = TryPcProject(pc, wx, wy, wz, sw, sh)
        if vis ~= nil then return vis, nx, ny end
    elseif cachedProjMode == "gs" then
        local vis, nx, ny = TryGsProject(pc, wx, wy, wz, sw, sh)
        if vis ~= nil then return vis, nx, ny end
    end

    -- Probe path (runs once per scene/reset, then caches)
    local vis, nx, ny = TryPcProject(pc, wx, wy, wz, sw, sh)
    if vis ~= nil then
        cachedProjMode = "pc"
        return vis, nx, ny
    end

    local vis2, nx2, ny2 = TryGsProject(pc, wx, wy, wz, sw, sh)
    if vis2 ~= nil then
        cachedProjMode = "gs"
        return vis2, nx2, ny2
    end

    local cam = EnsureCam(pc, camRef, sw, sh)
    if cam then
        cachedProjMode = "cam"
        return ProjectWithCameraMath(cam, wx, wy, wz)
    end
    return false, 0.0, 0.0
end

local function IsValidVec(v)
    return v and type(v.X) == "number" and type(v.Y) == "number" and type(v.Z) == "number"
        and v.X == v.X and v.Y == v.Y and v.Z == v.Z
end

local function IsNonZeroVec(x, y, z)
    return math.abs(x) > 1e-4 or math.abs(y) > 1e-4 or math.abs(z) > 1e-4
end

-- Read real animated world position of a bone (auto-caches winning path for 60 FPS speed)
local function SafeReadBoneWorldPos(comp, boneFName, boneName, boneIdx)
    if cachedBoneMode == "socket" then
        local ok, x, y, z = pcall(function()
            local pos = comp:GetSocketLocation(boneFName)
            if IsValidVec(pos) then return pos.X, pos.Y, pos.Z end
            return nil
        end)
        if ok and x ~= nil then return x, y, z end
    elseif cachedBoneMode == "bone" then
        local ok, x, y, z = pcall(function()
            local pos = comp:GetBoneLocation(boneFName, 0)
            if IsValidVec(pos) then return pos.X, pos.Y, pos.Z end
            return nil
        end)
        if ok and x ~= nil then return x, y, z end
    elseif cachedBoneMode == "xform" then
        local ok, x, y, z = pcall(function()
            local tf = comp:GetSocketTransform(boneFName, 0)
            if tf and IsValidVec(tf.Translation) then
                return tf.Translation.X, tf.Translation.Y, tf.Translation.Z
            end
            return nil
        end)
        if ok and x ~= nil then return x, y, z end
    end

    -- Probe order
    local ok, x, y, z = pcall(function()
        local pos = comp:GetSocketLocation(boneFName)
        if IsValidVec(pos) then return pos.X, pos.Y, pos.Z end
        return nil
    end)
    if ok and x ~= nil and (IsNonZeroVec(x, y, z) or boneIdx == 0) then
        if IsNonZeroVec(x, y, z) then cachedBoneMode = "socket" end
        return x, y, z
    end

    local ok2, x2, y2, z2 = pcall(function()
        local pos = comp:GetBoneLocation(boneFName, 0)
        if IsValidVec(pos) then return pos.X, pos.Y, pos.Z end
        return nil
    end)
    if ok2 and x2 ~= nil and IsNonZeroVec(x2, y2, z2) then
        cachedBoneMode = "bone"
        return x2, y2, z2
    end

    local ok3, x3, y3, z3 = pcall(function()
        local tf = comp:GetSocketTransform(boneFName, 0)
        if tf and IsValidVec(tf.Translation) then
            return tf.Translation.X, tf.Translation.Y, tf.Translation.Z
        end
        return nil
    end)
    if ok3 and x3 ~= nil and IsNonZeroVec(x3, y3, z3) then
        cachedBoneMode = "xform"
        return x3, y3, z3
    end

    if boneName and boneName ~= "" then
        local ok4, x4, y4, z4 = pcall(function()
            local pos = comp:GetSocketLocation(FName(boneName))
            if IsValidVec(pos) then return pos.X, pos.Y, pos.Z end
            return nil
        end)
        if ok4 and x4 ~= nil then return x4, y4, z4 end
    end

    if ok and x ~= nil then return x, y, z end
    return nil
end

local function ResolveLeaderPoseOrSelf(comp)
    -- Modular characters (Body + Hair + Clothes) share one LeaderPoseComponent/MasterPoseComponent
    local ok, leader = pcall(function()
        local l = comp.LeaderPoseComponent
        if l and l:IsValid() then return l end
        local m = comp.MasterPoseComponent
        if m and m:IsValid() then return m end
        return nil
    end)
    if ok and leader and leader:IsValid() then
        return leader
    end
    return comp
end

local function ScanSkeletalMeshes(pc)
    enrolledMeshes = {}
    local ok, comps = pcall(FindAllOf, "SkeletalMeshComponent")
    if not ok or not comps then return end

    -- Deduplicate modular meshes per actor (keep one master/leader skeleton per actor!)
    local bestByActor = {}
    local anyRecentlyRendered = false

    for _, rawComp in ipairs(comps) do
        pcall(function()
            if not rawComp or not rawComp:IsValid() then return end
            local comp = ResolveLeaderPoseOrSelf(rawComp)
            if not comp or not comp:IsValid() then return end

            local fullName = comp:GetFullName() or ""
            if IsIgnoredObjectName(fullName) then return end

            local regOk, isReg = pcall(function() return comp:IsRegistered() end)
            if regOk and not isReg then return end
            local visOk, isVis = pcall(function() return comp:IsVisible() end)
            if visOk and not isVis then return end
            local hidOk, hidInGame = pcall(function() return comp.bHiddenInGame end)
            if hidOk and hidInGame then return end

            local ownerName = ""
            local ownerHidden = false
            pcall(function()
                local owner = comp:GetOwner()
                if owner and owner:IsValid() then
                    ownerName = owner:GetFullName() or ""
                    local hOk, h = pcall(function() return owner:IsHidden() end)
                    if hOk and h then ownerHidden = true end
                end
            end)
            if ownerHidden then return end
            if ownerName ~= "" and IsIgnoredObjectName(ownerName) then return end

            local numOk, numBones = pcall(function() return comp:GetNumBones() end)
            if not numOk or type(numBones) ~= "number" or numBones <= 0 then return end

            local rendered = false
            pcall(function()
                if rawComp:WasRecentlyRendered(1.0) or comp:WasRecentlyRendered(1.0) then
                    rendered = true
                end
            end)
            if rendered then anyRecentlyRendered = true end

            local actorKey = ownerName ~= "" and ownerName or fullName
            local existing = bestByActor[actorKey]
            if not existing
                or (rendered and not existing.rendered)
                or (rendered == existing.rendered and numBones > existing.numBones) then
                bestByActor[actorKey] = {
                    comp = comp,
                    actorKey = actorKey,
                    shortName = CleanActorName(actorKey),
                    numBones = numBones,
                    rendered = rendered,
                }
            end
        end)
    end

    local candidates = {}
    for _, cand in pairs(bestByActor) do
        -- If we have actively rendered characters on screen, skip offscreen/dormant ones
        if (not anyRecentlyRendered) or cand.rendered then
            table.insert(candidates, cand)
        end
    end

    table.sort(candidates, function(a, b)
        if a.rendered ~= b.rendered then return a.rendered end
        return a.numBones > b.numBones
    end)

    local totalEnrolled = 0
    local meshSummary = {}
    for _, cand in ipairs(candidates) do
        if totalEnrolled >= MAX_TOTAL_BONES then break end
        pcall(function()
            local comp = cand.comp
            local numBones = cand.numBones
            local filterMicro = (numBones > MAX_BONES_PER_ACTOR)
            local boneList = {}
            local depthByName = {}

            for b = 0, numBones - 1 do
                if totalEnrolled >= MAX_TOTAL_BONES or #boneList >= MAX_BONES_PER_ACTOR then break end
                local bnOk, boneFName = pcall(function() return comp:GetBoneName(b) end)
                if bnOk and boneFName then
                    local bName = boneFName:ToString()
                    if bName and bName ~= "" and bName ~= "None" then
                        local keep = true
                        if filterMicro and IsLowPriorityMicroBone(bName:lower()) then
                            keep = false
                        end
                        if keep then
                            local pName = ""
                            pcall(function()
                                local pf = comp:GetParentBone(boneFName)
                                if pf then
                                    local ps = pf:ToString()
                                    if ps and ps ~= "" and ps ~= "None" then
                                        pName = ps
                                    end
                                end
                            end)
                            local depth = 0
                            if pName ~= "" and depthByName[pName] ~= nil then
                                depth = depthByName[pName] + 1
                            end
                            depthByName[bName] = depth

                            table.insert(boneList, {
                                idx = b,
                                fName = boneFName,
                                name = bName,
                                parentName = pName,
                                key = cand.actorKey .. "#" .. bName,
                                parentKey = (pName ~= "") and (cand.actorKey .. "#" .. pName) or "",
                                depth = depth,
                            })
                            totalEnrolled = totalEnrolled + 1
                        end
                    end
                end
            end

            if #boneList > 0 then
                table.insert(enrolledMeshes, {
                    comp = comp,
                    actorKey = cand.actorKey,
                    shortName = cand.shortName,
                    rendered = cand.rendered,
                    bones = boneList,
                })
                table.insert(meshSummary, string.format("%s(%d/%d,vis=%d)",
                    cand.shortName, #boneList, numBones, cand.rendered and 1 or 0))
            end
        end)
    end

    currentScene = SafeGetSceneName(pc)
    local sig = currentScene .. "|" .. table.concat(meshSummary, ",")
    if sig ~= lastLoggedSig then
        lastLoggedSig = sig
        diagLogged = false
        cachedProjMode = nil
        LogBridge(string.format("Scan scene='%s' actors=%d bones=%d [%s]",
            currentScene, #enrolledMeshes, totalEnrolled, table.concat(meshSummary, ", ")))
    end
end

local function PublishRigSnapshot(sw, sh)
    local items = {}
    for _, key in ipairs(boneOrderList) do
        local b = bonesByKey[key]
        if b then
            local s = string.format(
                '{"i":%d,"sk":"%s","n":"%s","p":%d,"d":%d,"k":1,"r":%.3f,"x":%.3f,"y":%.3f,"z":%.3f,"sx":%.4f,"sy":%.4f,"v":%d}',
                b.order,
                JsonEscape(b.shortSkeleton),
                JsonEscape(b.name),
                b.parentOrder,
                b.depth,
                b.rate,
                b.x, b.y, b.z,
                b.sx, b.sy,
                b.visible and 1 or 0
            )
            table.insert(items, s)
        end
    end

    local pickParts = {}
    for _, axis in ipairs(AXIS_NAMES) do
        local pk = picks[axis]
        if pk then
            table.insert(pickParts, string.format('"%s":%d', axis, pk.order))
        end
    end

    local srcStr = (#items > 0) and "ue3d" or "none"
    local footer = string.format(
        ',"pid":%d,"game":"%s","scene":"%s","sw":%d,"sh":%d,"src":"%s","picks":{%s}',
        pidNum,
        JsonEscape(gameTitle),
        JsonEscape(currentScene),
        math.floor(sw),
        math.floor(sh),
        srcStr,
        table.concat(pickParts, ",")
    )

    local budget = math.max(2048, MAX_UDP_PAYLOAD - #footer - 160)
    local chunks = {}
    local curChunk = {}
    local curBytes = 0

    for _, item in ipairs(items) do
        local sz = #item + 1
        if #curChunk > 0 and curBytes + sz > budget then
            table.insert(chunks, curChunk)
            curChunk = {}
            curBytes = 0
        end
        table.insert(curChunk, item)
        curBytes = curBytes + sz
    end
    if #curChunk > 0 or #chunks == 0 then
        table.insert(chunks, curChunk)
    end

    rigSeq = rigSeq + 1
    local totalParts = #chunks
    for idx, ch in ipairs(chunks) do
        local pkt = string.format(
            '{"type":"rig","seq":%d,"part":%d,"of":%d,"b":[%s]%s}',
            rigSeq,
            idx - 1,
            totalParts,
            table.concat(ch, ","),
            (idx == totalParts) and footer or ""
        )
        SendJson(pkt)
    end
end

local function CollectAndPublishSnapshot(dtSec, pc)
    for _, b in pairs(bonesByKey) do
        b.seen = false
    end

    local sw, sh = SafeGetViewportSize(pc)
    local camRef = {}
    local pendingParents = {}

    for _, entry in ipairs(enrolledMeshes) do
        local comp = entry.comp
        local validOk, isValid = pcall(function() return comp and comp:IsValid() end)
        if validOk and isValid then
            for _, boneInfo in ipairs(entry.bones) do
                local wx, wy, wz = SafeReadBoneWorldPos(comp, boneInfo.fName, boneInfo.name, boneInfo.idx)
                if wx ~= nil then
                    -- Map Unreal Z-up (X=fwd, Y=right, Z=up) -> MFP (X, Y=up, Z=right)
                    local mx, my, mz = wx, wz, wy
                    local key = boneInfo.key
                    local st = bonesByKey[key]
                    if not st then
                        st = {
                            key = key,
                            shortSkeleton = entry.shortName,
                            name = boneInfo.name,
                            depth = boneInfo.depth,
                            order = nextOrder,
                            parentOrder = -1,
                            comp = comp,
                            fName = boneInfo.fName,
                            boneIdx = boneInfo.idx,
                            x = mx, y = my, z = mz,
                            ux = wx, uy = wy, uz = wz,
                            sx = 0, sy = 0,
                            visible = false,
                            travel = 0,
                            rate = 0,
                            seen = true,
                        }
                        nextOrder = nextOrder + 1
                        bonesByKey[key] = st
                        bonesByOrder[st.order] = st
                        table.insert(boneOrderList, key)
                    else
                        st.comp = comp
                        st.fName = boneInfo.fName
                        st.boneIdx = boneInfo.idx
                    end

                    if boneInfo.parentKey ~= "" then
                        pendingParents[st] = boneInfo.parentKey
                    end

                    local prev = lastPosByKey[key]
                    if prev then
                        local dx = mx - prev.x
                        local dy = my - prev.y
                        local dz = mz - prev.z
                        st.travel = st.travel + math.sqrt(dx * dx + dy * dy + dz * dz)
                    end
                    lastPosByKey[key] = { x = mx, y = my, z = mz }
                    st.x, st.y, st.z = mx, my, mz
                    st.ux, st.uy, st.uz = wx, wy, wz
                    st.seen = true
                end
            end
        end
    end

    for st, pKey in pairs(pendingParents) do
        local pSt = bonesByKey[pKey]
        if pSt then
            st.parentOrder = pSt.order
        end
    end

    local deadKeys = {}
    for key, st in pairs(bonesByKey) do
        if not st.seen then
            table.insert(deadKeys, key)
        end
    end
    if #deadKeys > 0 then
        local deadSet = {}
        for _, k in ipairs(deadKeys) do
            deadSet[k] = true
            local st = bonesByKey[k]
            if st then bonesByOrder[st.order] = nil end
            bonesByKey[k] = nil
            lastPosByKey[k] = nil
            for axis, pk in pairs(picks) do
                if pk.key == k then picks[axis] = nil end
            end
        end
        local newOrder = {}
        for _, k in ipairs(boneOrderList) do
            if not deadSet[k] then table.insert(newOrder, k) end
        end
        boneOrderList = newOrder
    end

    local invDt = 1.0 / math.max(dtSec, 0.05)
    local visibleCount = 0
    local movingCount = 0
    local maxRate = 0.0
    local sampleMid = nil
    local topMover = nil

    for idx, key in ipairs(boneOrderList) do
        local st = bonesByKey[key]
        if st then
            st.rate = st.travel * invDt
            st.travel = 0
            st.visible, st.sx, st.sy = ProjectToScreen(pc, camRef, st.ux, st.uy, st.uz, sw, sh)
            if st.visible then visibleCount = visibleCount + 1 end
            if st.rate > 0.05 then movingCount = movingCount + 1 end
            if st.rate > maxRate then
                maxRate = st.rate
                topMover = st
            end
            if idx == math.min(10, #boneOrderList) then
                sampleMid = st
            end
        end
    end

    if (not diagLogged or nowMs >= nextMotionDiagMs) and #boneOrderList > 0 then
        diagLogged = true
        nextMotionDiagMs = nowMs + 6000
        local pcName = "nil"
        if pc then pcall(function() pcName = pc:GetFullName() or "valid" end) end
        local camInfo = (camRef.cam) and string.format("cam=(%.1f,%.1f,%.1f)", camRef.cam.lx, camRef.cam.ly, camRef.cam.lz) or "cam=pc"
        local ref = topMover or sampleMid
        local nodeInfo = ref and string.format("%s.%s pos=(%.1f,%.1f,%.1f) scr=(%.3f,%.3f) vis=%d rate=%.2f",
            ref.shortSkeleton, ref.name, ref.ux, ref.uy, ref.uz, ref.sx, ref.sy, ref.visible and 1 or 0, ref.rate) or "none"
        LogBridge(string.format("ProjDiag pc=%s vp=%dx%d %s vis=%d/%d mov=%d sample=[%s]",
            CleanActorName(pcName), math.floor(sw), math.floor(sh), camInfo, visibleCount, #boneOrderList, movingCount, nodeInfo))
    end

    PublishRigSnapshot(sw, sh)
end

local function SendBoundSamples(pc)
    if next(picks) == nil then return end
    local sw, sh = SafeGetViewportSize(pc)
    local camRef = {}

    if clockBaseMs < 0 then clockBaseMs = nowMs end
    local parts = {}

    for _, axis in ipairs(AXIS_NAMES) do
        local pk = picks[axis]
        if pk then
            local st = bonesByKey[pk.key] or bonesByOrder[pk.order]
            if st and st.comp then
                local validOk, isValid = pcall(function() return st.comp:IsValid() end)
                if validOk and isValid then
                    local wx, wy, wz = SafeReadBoneWorldPos(st.comp, st.fName, st.name, st.boneIdx or 1)
                    if wx ~= nil then
                        local mx, my, mz = wx, wz, wy
                        st.x, st.y, st.z = mx, my, mz
                        st.ux, st.uy, st.uz = wx, wy, wz
                        local _, sx, sy = ProjectToScreen(pc, camRef, wx, wy, wz, sw, sh)

                        local refFrag = ""
                        if pk.refOrder and pk.refOrder >= 0 then
                            local rSt = bonesByKey[pk.refKey] or bonesByOrder[pk.refOrder]
                            if rSt and rSt.comp then
                                local rwx, rwy, rwz = SafeReadBoneWorldPos(rSt.comp, rSt.fName, rSt.name, rSt.boneIdx or 1)
                                if rwx ~= nil then
                                    refFrag = string.format(',"rx":%.5f,"ry":%.5f,"rz":%.5f', rwx, rwz, rwy)
                                end
                            end
                        end

                        table.insert(parts, string.format(
                            '{"a":"%s","i":%d,"x":%.5f,"y":%.5f,"z":%.5f,"sx":%.4f,"sy":%.4f%s}',
                            pk.axis, pk.order, mx, my, mz, sx, sy, refFrag
                        ))
                    end
                end
            end
        end
    end

    if #parts > 0 then
        local tMs = math.max(0.0, nowMs - clockBaseMs)
        SendJson(string.format('{"type":"sample","t":%.1f,"n":[%s]}', tMs, table.concat(parts, ",")))
    end
end

local function HandleCommand(json)
    if not json or json == "" then return end
    local cmd = TryGetJsonString(json, "cmd") or ""

    if cmd == "clear" or json:find('"clear"', 1, true) then
        picks = {}
        nextReportMs = 0
        return
    end

    if cmd == "unbind" then
        local axis = TryGetJsonString(json, "axis") or "L0"
        picks[axis] = nil
        nextReportMs = 0
        return
    end

    if cmd == "report_hz" or json:find('"report_hz"', 1, true) then
        local hz = TryGetJsonNumber(json, "hz") or TryGetJsonNumber(json, "report_hz")
        if hz then
            hz = math.max(0.5, math.min(60.0, hz))
            reportIntervalMs = math.max(16, math.floor(1000.0 / hz))
            nextReportMs = 0
        end
        return
    end

    if cmd == "sample_hz" or json:find('"sample_hz"', 1, true) then
        local hz = TryGetJsonNumber(json, "hz") or TryGetJsonNumber(json, "sample_hz")
        if hz then
            hz = math.max(10.0, math.min(120.0, hz))
            sampleIntervalMs = math.max(8, math.floor(1000.0 / hz))
            nextSampleMs = 0
        end
        return
    end

    if cmd == "select" or json:find('"select"', 1, true) then
        local axis = TryGetJsonString(json, "axis") or "L0"
        local nodeOrder = TryGetJsonNumber(json, "node") or TryGetJsonNumber(json, "select") or -1
        local nodeKey = TryGetJsonString(json, "key")
        local refOrder = TryGetJsonNumber(json, "ref") or -1

        if nodeOrder < 0 and (not nodeKey or nodeKey == "") then
            picks[axis] = nil
            nextReportMs = 0
            return
        end

        local target = (nodeOrder >= 0 and bonesByOrder[math.floor(nodeOrder)]) or (nodeKey and bonesByKey[nodeKey])
        if not target then return end

        local pk = {
            axis = axis,
            order = target.order,
            key = target.key,
            refOrder = -1,
            refKey = "",
        }
        if refOrder >= 0 then
            local refSt = bonesByOrder[math.floor(refOrder)]
            if refSt then
                pk.refOrder = refSt.order
                pk.refKey = refSt.key
            end
        end
        picks[axis] = pk
        nextSampleMs = 0
        nextReportMs = 0
        LogBridge(string.format("Bound %s -> %s (order=%d, ref=%d)", axis, target.key, target.order, pk.refOrder))
    end
end

local function PollTransport()
    if not ConnectPipes() then return false end
    local ok = pcall(function()
        txPipe:write("P\n")
        txPipe:flush()
        for _ = 1, 128 do
            local line = rxPipe:read("*l")
            if not line or line == "OK" then break end
            if line:sub(1, 2) == "I " then
                local p, g = line:match("^I (%d+) (.*)$")
                if p then pidNum = tonumber(p) or pidNum end
                if g and g ~= "" then gameTitle = g end
            elseif line:sub(1, 2) == "W " then
                local w, h = line:match("^W (%d+) (%d+)")
                if w and h then
                    local wn, hn = tonumber(w), tonumber(h)
                    if wn and wn > 100 and hn and hn > 100 then
                        clientW, clientH = wn, hn
                    end
                end
            elseif line:sub(1, 2) == "C " then
                HandleCommand(line:sub(3))
            end
        end
    end)
    if not ok then
        txPipe = nil
        rxPipe = nil
        return false
    end
    return true
end

-- Main loop: 1ms high-res polling + real os.clock() timestamps so ExecuteInGameThread runs every single game frame (~60 FPS)!
local tickBusy = false
local announced = false

LoopAsync(1, function()
    if tickBusy then return false end
    tickBusy = true

    ExecuteInGameThread(function()
        pcall(function()
            if not ConnectPipes() then
                tickBusy = false
                return
            end

            -- Real monotonic millisecond clock (never drifts or under-counts like fixed increments)
            nowMs = os.clock() * 1000.0

            if nextPollMs == 0 or nowMs >= nextPollMs then
                if PollTransport() then
                    nextPollMs = nowMs + 30
                end
            end

            if not announced then
                announced = true
                LogBridge("MFP_SkeletonBridge Lua mod active (game=" .. gameTitle .. ", pid=" .. tostring(pidNum) .. ")")
            end

            local pc = SafeGetPlayerController()

            if nowMs >= nextScanMs then
                ScanSkeletalMeshes(pc)
                nextScanMs = nowMs + ((#enrolledMeshes > 0) and 1500 or 400)
            end

            if nowMs >= nextReportMs then
                local dtSec = (lastReportMs > 0) and ((nowMs - lastReportMs) / 1000.0) or 0.016
                lastReportMs = nowMs
                nextReportMs = nowMs + reportIntervalMs
                CollectAndPublishSnapshot(dtSec, pc)
            end

            if nowMs >= nextSampleMs then
                nextSampleMs = nowMs + sampleIntervalMs
                SendBoundSamples(pc)
            end
        end)
        tickBusy = false
    end)

    return false
end)
