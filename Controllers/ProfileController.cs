using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Sky.PlayerInfo.Models;
using Sky.PlayerInfo.Service;

namespace Sky.PlayerInfo.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ProfileController : ControllerBase
    {

        private readonly ILogger<ProfileController> _logger;
        private ProfileServie profileServie;
        private CacheService cacheService;

        public ProfileController(ILogger<ProfileController> logger, ProfileServie profileServie, CacheService cacheService)
        {
            _logger = logger;
            this.profileServie = profileServie;
            this.cacheService = cacheService;
        }

        [HttpGet]
        public async Task<object> Get()
        {
            var full = await profileServie.GetFullResponse("b876ec32e396476ba1158438d83c67d4", "");
            return full;
        }

        [HttpGet]
        [Route("{userId}/{profileId}")]
        public async Task<object> GetProfile(string userId, string profileId, DateTimeOffset maxAge = default)
        {
            Guid.TryParse(profileId, out Guid parsedProfile);
            Guid.TryParse(userId, out Guid parsedUserId);
            _logger.LogInformation($"Getting profile {parsedProfile} for user {parsedUserId}, maxAge: {maxAge}");
            Response.ContentType = "application/json"; // the header triggers automatic serialization
            var profile = await cacheService.GetProfileJson(parsedUserId, parsedProfile, maxAge)
                ?? throw new ProfileNotFoundException(userId);
            return JsonSerializer.Deserialize<object>(profile);
        }
        [HttpGet]
        [Route("{userId}/{profileId}/museum")]
        public async Task<Models.Museum.Player> GetMuseum(string userId, string profileId, DateTimeOffset maxAge = default)
        {
            Guid.TryParse(profileId, out Guid parsedProfile);
            Guid.TryParse(userId, out Guid parsedUserId);
            return await cacheService.GetMuseum(parsedUserId, parsedProfile, maxAge);
        }

        [HttpGet]
        [Route("{userId}/hypixel")]
        public async Task<object> HypixelProfile(string userId, DateTimeOffset maxAge = default)
        {
            Guid.TryParse(userId, out Guid parsedUserId);
            Response.ContentType = "application/json"; // the header triggers automatic serialization
            return await cacheService.GetProfileData(parsedUserId, maxAge);
        }

        [HttpGet]
        [Route("{userId}")]
        public Task<ProfileRoot> GetProfiles(string userId, DateTimeOffset maxAge = default)
        {
            return profileServie.GetProfiles(userId, maxAge);
        }

        [HttpGet]
        [Route("{userId}/active")]
        public Task<string?> GetActiveProfile(string userId)
        {
            return profileServie.GetActiveProfile(userId);
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data")]
        public Task<Data> GetProfileData(string userId, string profileId)
        {
            return profileServie.GetProfileData(userId, profileId);
        }
        [HttpGet]
        [Route("{userId}/{profileId}/data/collections")]
        public async Task<Dictionary<string, CollectionItem>> GetProfileCollections(string userId, string profileId)
        {
            return await profileServie.GetCollections(userId, profileId);
        }
        [HttpGet]
        [Route("{userId}/{profileId}/data/slayers")]
        public async Task<Dictionary<string, SlayerElem>> GetProfileSlayers(string userId, string profileId)
        {
            var data = await profileServie.GetSlayer(userId, profileId);
            return data.Select(c => (c.Key, new SlayerElem()
            {
                Level = new SlayerElem.SlayerLvl()
                {
                    // zombie slayer level 7 is called level_7_special so the shortest part is the level
                    currentLevel = int.Parse(c.Value.claimed_levels?.LastOrDefault().Key?.Split('_').Where(p => p.Length <= 2).LastOrDefault() ?? "0")
                }
            }))
                .ToDictionary(c => c.Key, c => c.Item2);
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data/forge")]
        public async Task<ForgeData> GetProfileForge(string userId, string profileId)
        {
            return await profileServie.GetForgeData(userId, profileId);
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data/full")]
        public async Task<IActionResult> GetProfileFull(string userId, string profileId, bool forceRefresh = false)
        {
            var raw = await profileServie.GetFullRawResponse(userId, profileId, forceRefresh);
            return Content(raw, "application/json");
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data/garden")]
        public async Task<ActionResult<GardenData>> GetProfileGarden(string userId, string profileId)
        {
            if (!Guid.TryParse(userId, out var parsedUserId))
                return BadRequest("userId must be a uuid");
            var garden = await profileServie.GetGardenData(parsedUserId.ToString("n"), profileId);
            return garden == null ? NotFound("no profile found for the player") : garden;
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data/greenhouse/debug")]
        public async Task<IActionResult> GetGreenhouseDebug(string userId, string profileId, bool forceRefresh = false)
        {
            var raw = await profileServie.GetGreenhouseDebugData(userId, profileId, forceRefresh);
            return Ok(raw);
        }

        [HttpGet]
        [Route("{userId}/{profileId}/data/greenhouse")]
        public async Task<GreenhouseData> GetProfileGreenhouse(string userId, string profileId, bool forceRefresh = false)
        {
            _logger.LogInformation("Getting greenhouse data for {UserId} profile {ProfileId}, forceRefresh: {ForceRefresh}", userId, profileId, forceRefresh);
            return await profileServie.GetGreenhouseData(userId, profileId, forceRefresh);
        }


        public class SlayerElem
        {
            public SlayerLvl Level { get; set; }
            public class SlayerLvl
            {
                public int currentLevel { get; set; }
            }
        }
    }
}
