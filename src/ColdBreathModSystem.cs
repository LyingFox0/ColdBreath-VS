using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace ColdBreath
{
    /// <summary>Saved as VintagestoryData/ModConfig/coldbreath.json</summary>
    public class ColdBreathConfig
    {
        public float MaxTemperature = 5f;      // breath appears below this (Celsius)
        public float FullEffectTemperature = -15f;
        public float BreathIntervalSeconds = 3.5f;
        public float Opacity = 1f;             // 0 to 2
        public bool ShowOwnBreath = true;
        public bool ShowOtherPlayers = true;
        public float OtherPlayerRange = 32f;

        // Indoors / warmth model. Effective temperature =
        //   outdoor climate temperature
        //   + IndoorBonus                         (when standing in an enclosed room)
        //   + HeatSourceBonusPerStrength * heat   (nearby fire, forge, etc.)
        public bool UseRoomDetection = true;
        public float IndoorBonus = 8f;
        public float HeatSourceBonusPerStrength = 1.5f;
        public float ShelteredBonus = 2f;        // roofed but not an enclosed room (porch, cave mouth)
    }

    public class ColdBreathModSystem : ModSystem
    {
        const int TickMs = 50;
        const float PuffSeconds = 0.45f;

        class Breath
        {
            public float UntilNext;
            public float Exhaling;
            public float Strength;
        }

        ICoreClientAPI capi;
        RoomRegistry roomRegistry;
        ColdBreathConfig config;
        readonly Dictionary<string, Breath> breaths = new Dictionary<string, Breath>();
        readonly Random rand = new Random();

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            LoadConfig();
            api.Event.RegisterGameTickListener(OnTick, TickMs);

            api.Event.LevelFinalize += () =>
            {
                try { roomRegistry = capi.ModLoader.GetModSystem<RoomRegistry>(); }
                catch (Exception e) { capi.Logger.Warning("[coldbreath] Room detection unavailable: {0}", e.Message); }
            };

            api.ChatCommands.Create("coldbreath")
                .WithDescription("Shows what Cold Breath currently sees around you")
                .HandleWith(_ =>
                {
                    var e = capi.World.Player?.Entity;
                    if (e == null) return TextCommandResult.Success("No player yet");
                    return TextCommandResult.Success(Describe(e));
                });
        }

        class Warmth
        {
            public float Outdoor;
            public float Effective;
            public bool Enclosed;
            public bool Sheltered;
            public float Heat;
            public bool RoomKnown;
        }

        Warmth Measure(EntityPlayer entity)
        {
            var pos = entity.Pos.XYZ.Add(0, entity.LocalEyePos.Y, 0).AsBlockPos;
            var accessor = capi.World.BlockAccessor;
            var climate = accessor.GetClimateAt(pos, EnumGetClimateMode.NowValues);
            var w = new Warmth { Outdoor = climate?.Temperature ?? 20f };

            // A roof overhead (rain can't reach this spot)
            w.Sheltered = accessor.GetRainMapHeightAt(pos) > pos.Y;

            // Same test the game's own body temperature uses for "inside a room"
            if (config.UseRoomDetection && roomRegistry != null)
            {
                try
                {
                    var room = roomRegistry.GetRoomForPosition(entity.Pos.AsBlockPos);
                    if (room != null)
                    {
                        w.RoomKnown = true;
                        w.Enclosed = room.ExitCount == 0 || room.SkylightCount < room.NonSkylightCount;
                    }
                }
                catch (Exception e)
                {
                    capi.Logger.Warning("[coldbreath] Room lookup failed: {0}", e.Message);
                }
            }

            // The server computes heat from fires etc. and syncs it to every client
            w.Heat = Math.Max(0f, entity.WatchedAttributes.GetTreeAttribute("bodyTemp")?.GetFloat("nearHeatSourceStrength") ?? 0f);

            float bonus = w.Heat * config.HeatSourceBonusPerStrength;
            if (w.Enclosed) bonus += config.IndoorBonus;
            else if (w.Sheltered) bonus += config.ShelteredBonus;

            w.Effective = w.Outdoor + bonus;
            return w;
        }

        string Describe(EntityPlayer entity)
        {
            var w = Measure(entity);
            return string.Format(
                "Outdoor {0:0.0}C, effective {1:0.0}C (threshold {2:0.0}C). Enclosed room: {3}{4}, roofed: {5}, heat source strength: {6:0.0}. Breath is {7}.",
                w.Outdoor, w.Effective, config.MaxTemperature,
                w.Enclosed, w.RoomKnown ? "" : " (room data unavailable)", w.Sheltered, w.Heat,
                w.Effective < config.MaxTemperature ? "visible" : "hidden");
        }

        void LoadConfig()
        {
            try
            {
                config = capi.LoadModConfig<ColdBreathConfig>("coldbreath.json") ?? new ColdBreathConfig();
                capi.StoreModConfig(config, "coldbreath.json");
            }
            catch (Exception e)
            {
                // Leave a broken file untouched so it can be fixed by hand
                capi.Logger.Warning("[coldbreath] Could not load config, using defaults: {0}", e.Message);
                config = new ColdBreathConfig();
            }
        }

        void OnTick(float dt)
        {
            if (capi.IsGamePaused) return;
            var self = capi.World.Player;
            if (self?.Entity == null) return;

            foreach (var player in capi.World.AllOnlinePlayers)
            {
                var entity = player.Entity;
                if (entity == null || !entity.Alive) continue;

                bool isSelf = player.PlayerUID == self.PlayerUID;
                if (isSelf ? !config.ShowOwnBreath : !config.ShowOtherPlayers) continue;
                if (player.WorldData?.CurrentGameMode == EnumGameMode.Spectator) continue;
                if (!isSelf && entity.Pos.DistanceTo(self.Entity.Pos.XYZ) > config.OtherPlayerRange) continue;

                if (!breaths.TryGetValue(player.PlayerUID, out var breath))
                {
                    breath = new Breath { UntilNext = (float)rand.NextDouble() * config.BreathIntervalSeconds };
                    breaths[player.PlayerUID] = breath;
                }

                breath.UntilNext -= dt;
                if (breath.UntilNext <= 0) StartBreath(entity, breath);

                if (breath.Exhaling > 0)
                {
                    breath.Exhaling -= dt;
                    SpawnPuff(entity, isSelf, breath.Strength);
                }
            }
        }

        void StartBreath(EntityPlayer entity, Breath breath)
        {
            var controls = entity.Controls;
            bool exerting = controls.Sprint && controls.TriesToMove;
            float interval = Math.Max(0.8f, config.BreathIntervalSeconds * (exerting ? 0.5f : 1f));
            breath.UntilNext = interval * (0.85f + 0.3f * (float)rand.NextDouble());

            var eyePos = entity.Pos.XYZ.Add(0, entity.LocalEyePos.Y, 0).AsBlockPos;
            if (capi.World.BlockAccessor.GetBlock(eyePos, BlockLayersAccess.Fluid).IsLiquid()) return;

            float effective = Measure(entity).Effective;
            if (effective >= config.MaxTemperature) return;

            float range = Math.Max(1f, config.MaxTemperature - config.FullEffectTemperature);
            float coldness = GameMath.Clamp((config.MaxTemperature - effective) / range, 0f, 1f);

            breath.Strength = 0.35f + 0.65f * coldness;
            breath.Exhaling = PuffSeconds;
        }

        void SpawnPuff(EntityPlayer entity, bool isSelf, float strength)
        {
            float yaw = entity.Pos.Yaw;
            Vec3f dir = new Vec3f(GameMath.Sin(yaw), 0, GameMath.Cos(yaw));
            bool firstPerson = isSelf && capi.World.Player.CameraMode == EnumCameraMode.FirstPerson;

            // Only the local player's look pitch is used; others breathe straight ahead
            if (isSelf) dir = entity.Pos.GetViewVector();

            // Start a bit further out in first person so it does not cover the screen
            double forward = firstPerson ? 0.45 : 0.3;
            Vec3d mouth = entity.Pos.XYZ.Add(
                entity.LocalEyePos.X + dir.X * forward,
                entity.LocalEyePos.Y - 0.14 + dir.Y * forward,
                entity.LocalEyePos.Z + dir.Z * forward
            );

            float alphaScale = config.Opacity * strength * (firstPerson ? 0.6f : 1f);
            int alpha = (int)GameMath.Clamp(70f * alphaScale, 0f, 255f);
            if (alpha <= 0) return;

            var velocity = new Vec3f(dir.X * 0.35f, dir.Y * 0.35f + 0.02f, dir.Z * 0.35f);

            var particles = new SimpleParticleProperties
            {
                MinQuantity = 1,
                AddQuantity = 1,
                Color = ColorUtil.ToRgba(alpha, 235, 240, 245),
                MinPos = mouth.Add(-0.025, -0.025, -0.025),
                AddPos = new Vec3d(0.05, 0.05, 0.05),
                MinVelocity = velocity.Add(-0.06f, -0.03f, -0.06f),
                AddVelocity = new Vec3f(0.12f, 0.08f, 0.12f),
                LifeLength = 0.8f,
                addLifeLength = 0.5f,
                GravityEffect = -0.01f,
                MinSize = 0.08f,
                MaxSize = 0.16f,
                SizeEvolve = new EvolvingNatFloat(EnumTransformFunction.LINEAR, 0.35f),
                OpacityEvolve = new EvolvingNatFloat(EnumTransformFunction.LINEAR, -(float)alpha),
                ParticleModel = EnumParticleModel.Quad,
                WithTerrainCollision = false,
                ShouldDieInLiquid = true,
                WindAffectednes = 0.2f
            };

            capi.World.SpawnParticles(particles);
        }
    }
}
