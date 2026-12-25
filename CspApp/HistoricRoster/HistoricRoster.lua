-- Historic Roster: CSP app for servers running HistoricRosterPlugin (AssettoServer).
-- Opens from the apps sidebar on the right. Reads rosters from the plugin's HTTP API,
-- sends admin actions as chat commands, and gets missing REAL cars/tracks with RosterTool.

-- ------------------------------------------------------------------ CSP compatibility
-- The app runs on any CSP build that runs Lua apps, release or preview/beta. Anything a build may not have (newer
-- functions, newer car and session fields) is looked up before it's used: on a build without it, only that one
-- feature turns off and everything else keeps working.

-- Does this CSP have t[key]? (Reading a missing field of a car or session state is an error, hence the pcall.)
local function has(t, key)
  if t == nil then return false end
  local ok, v = pcall(function() return t[key] end)
  return ok and v ~= nil
end

-- Calls t[key](...) if this CSP has it. Returns false if it hasn't or the call failed, else true and the results.
local function try(t, key, ...)
  if not has(t, key) then return false end
  return pcall(t[key], ...)
end

-- A field of a car or session state, or nil if this CSP's state hasn't got it (checked once per object and field).
local fieldOk = setmetatable({}, { __mode = 'k' })
local function field(obj, key)
  if obj == nil then return nil end
  local known = fieldOk[obj]
  if not known then known = {} fieldOk[obj] = known end
  local ok = known[key]
  if ok == nil then
    ok = pcall(function() return obj[key] end)
    known[key] = ok
  end
  if ok then return obj[key] end
  return nil
end

local clock = os.preciseClock or os.clock

-- Text drawn on screen: DirectWrite where this CSP has it, else the plain font.
local function drawText(text, size, pos, color)
  if ui.dwriteDrawText then ui.dwriteDrawText(text, size, pos, color) else ui.drawText(text, pos, color) end
end

local settingDefaults = {
  serverUrl = '',          -- manual override, e.g. http://127.0.0.1:8081
  toolPath = '',           -- manual override for RosterTool.exe
  category = '',
  watchMinutes = 30,
  classBox = true,         -- multi-class races: show your class position on screen while you drive
}
local storageOk, storage = try(ac, 'storage', settingDefaults)
local settings = storageOk and storage or settingDefaults -- (without ac.storage: not kept between sessions)

local appDir = ac.dirname()
local carsDir = ac.getFolder(ac.FolderID.ContentCars)
local tracksDir = ac.getFolder(ac.FolderID.ContentTracks)

local state = {
  query = '',
  list = nil,         -- /rosters response
  listError = nil,
  loadingList = false,
  selectedId = nil,
  roster = nil,       -- /roster/{id} response
  rosterError = nil,
  loadingRoster = false,
  active = nil,
  log = {},
  toolRunning = false,
  f1Year = tostring(os.date('%Y') - 1), f1Round = '',
  nascarYear = '2019', nascarSeries = '1', nascarRace = '',
  -- /roster_load options (Admin tab)
  loadOrder = 'StartingGrid', loadPercent = '100', loadWeather = true, loadStandIns = false,
}

local gridOrders = { 'StartingGrid', 'FinishingOrder', 'AsListed' }

local colors = {
  ok = rgbm(0.45, 0.85, 0.45, 1),
  bad = rgbm(1, 0.45, 0.4, 1),
  dim = rgbm(0.7, 0.7, 0.7, 1),
  head = rgbm(1, 0.8, 0.35, 1),
}

-- ------------------------------------------------------------------ helpers

local function addLog(line)
  for part in tostring(line):gmatch('[^\r\n]+') do
    table.insert(state.log, part)
    state.logGrew = true
  end
  while #state.log > 200 do table.remove(state.log, 1) end
end

local function urlEncode(s)
  return (tostring(s):gsub('[^%w%-_%.~]', function(c) return string.format('%%%02X', string.byte(c)) end))
end

local function baseUrl()
  if settings.serverUrl ~= '' then return settings.serverUrl:gsub('/+$', '') end
  local okIp, ip = try(ac, 'getServerIP')
  local okPort, port = try(ac, 'getServerPortHTTP')
  port = okPort and tonumber(port) or nil
  if okIp and ip and ip ~= '' and port and port > 0 then return 'http://' .. ip .. ':' .. port end
  return nil
end

local function getJson(path, callback)
  local base = baseUrl()
  if not base then callback('Not connected to a server (or set the server address under Settings).') return end
  web.get(base .. '/historicroster/' .. path, function(err, response)
    if err then callback(err) return end
    if response.status ~= 200 then callback('HTTP ' .. response.status .. ' (is HistoricRosterPlugin enabled on this server?)') return end
    local ok, data = pcall(JSON.parse, response.body)
    if not ok or type(data) ~= 'table' then callback('Invalid response from server') return end
    callback(nil, data)
  end)
end

-- Only the last search asked for counts: an older one can be answered later.
local listRequest = 0
local function refreshList()
  listRequest = listRequest + 1
  local request = listRequest
  state.loadingList = true
  local q = 'rosters?limit=100&q=' .. urlEncode(state.query) .. '&category=' .. urlEncode(settings.category)
  getJson(q, function(err, data)
    if request ~= listRequest then return end
    state.loadingList = false
    state.listError = err
    if data then state.list = data end
  end)
  getJson('active', function(err, data) if data then state.active = data end end)
end

local function loadRoster(id)
  state.selectedId = id
  state.loadingRoster = true
  state.roster = nil
  getJson('roster/' .. urlEncode(id), function(err, data)
    if state.selectedId ~= id then return end -- another race was picked meanwhile
    state.loadingRoster = false
    if data and not data.name then err, data = 'Invalid response from server', nil end
    state.rosterError = err
    state.roster = data
  end)
end

local function sendCommand(cmd)
  addLog('> ' .. cmd)
  local ok, sent = try(ac, 'sendChatMessage', cmd)
  if not ok or sent == false then addLog('Could not send (not online, or sending too fast).') end
end

-- The roster seat bookings apply to: the one waiting for a restart, else the one running.
local function loadedRosterId()
  local a = state.active
  if not a then return nil end
  if a.pending then return a.pending.id end
  if a.running then return a.running.id end
  return nil
end

-- Re-read the grid (and status) shortly after a command, so bookings show up.
local function refreshSoon()
  setTimeout(function()
    getJson('active', function(err, data) if data then state.active = data end end)
    -- Reload the grid in place (no "Loading..." flash).
    local id = state.selectedId
    if id then
      getJson('roster/' .. urlEncode(id), function(err, data)
        if data and state.selectedId == id then state.roster, state.rosterError = data, nil end
      end)
    end
  end, 1.5)
end

local function myName()
  return ac.getDriverName(0) or ''
end

-- Links come from whatever server you joined: only web pages are opened, never files or programs.
local function openLink(url)
  if type(url) == 'string' and url:lower():match('^https?://') then
    try(os, 'openURL', url)
  else
    addLog('Not a web link, so not opened: ' .. tostring(url))
  end
end

-- Asked for every car in every frame: remembered for a few seconds.
local folders, foldersAt = {}, -1e9
local function folderExists(dir)
  local now = clock()
  if now - foldersAt > 3 then folders, foldersAt = {}, now end
  local there = folders[dir]
  if there == nil then
    there = io.dirExists(dir)
    folders[dir] = there
  end
  return there
end

-- Is a needed real car/track installed on THIS PC?
local function installedLocally(item)
  if not item.folder then return false end
  if item.kind == 'track' then
    local dir = tracksDir .. '/' .. item.folder
    if item.layout then return folderExists(dir .. '/' .. item.layout) end
    return folderExists(dir)
  end
  return folderExists(carsDir .. '/' .. item.folder)
end

local function missingLocally()
  local list = {}
  if state.roster and state.roster.needs then
    for _, item in ipairs(state.roster.needs) do
      if not installedLocally(item) then table.insert(list, item) end
    end
  end
  return list
end

local function toolPath()
  if settings.toolPath ~= '' then return settings.toolPath end
  local p = appDir .. '/tool/RosterTool.exe'
  if io.fileExists(p) then return p end
  return nil
end

local function runTool(items)
  local exe = toolPath()
  if not exe then
    addLog('RosterTool not found. Run "RosterTool install-app" (it copies the tool here) or set its path in Settings.')
    return
  end
  local file = appDir .. '/pending_items.json'
  io.save(file, JSON.stringify(items))
  if not has(os, 'runConsoleProcess') then
    addLog('This CSP build can\'t start programs from an app. Run this yourself:')
    addLog('"' .. exe .. '" get "' .. file .. '" --watch ' .. tostring(settings.watchMinutes))
    return
  end
  state.toolRunning = true
  addLog('Running RosterTool for ' .. #items .. ' item(s)...')
  local started, problem = pcall(os.runConsoleProcess, {
    filename = exe,
    arguments = { 'get', file, '--watch', tostring(settings.watchMinutes) },
    workingDirectory = exe:match('^(.*)[/\\]') or appDir,
    terminateWithScript = false,
    dataCallback = function(err, data) if data ~= nil then addLog(data) end end,
  }, function(err, result)
    state.toolRunning = false
    if err then addLog('RosterTool: ' .. tostring(err)) elseif result and (result.exitCode or 0) ~= 0 then addLog('RosterTool failed (see above).') else addLog('RosterTool finished.') end
  end)
  if not started then
    state.toolRunning = false
    addLog('RosterTool could not be started: ' .. tostring(problem))
  end
end

-- Server messages (replies to /roster_ commands) are copied into the app log; they still show in chat.
try(ac, 'onChatMessage', function(message, senderCarIndex)
  if senderCarIndex == -1 then
    message = tostring(message)
    addLog(message)
    -- An import or a load takes the server a while: these replies say it's done.
    if message:match('^Saved ') then refreshList() end
    if message:match('^Loaded ') or message:match('^Restored ') then refreshSoon() end
  end
  return false
end)

-- ------------------------------------------------------------------ tabs

local function tabRaces()
  local q, changed, enter = ui.inputText('Search (e.g. "le mans 2008", "monaco")', state.query, ui.InputTextFlags.None)
  state.query = q
  ui.sameLine()
  if ui.button('Search') or enter then refreshList() end

  local categories = state.list and state.list.categories or {}
  ui.setNextItemWidth(160)
  ui.combo('Series', settings.category == '' and 'All' or settings.category, ui.ComboFlags.None, function()
    if ui.selectable('All', settings.category == '') then settings.category = '' refreshList() end
    for _, c in ipairs(categories) do
      if ui.selectable(c, settings.category == c) then settings.category = c refreshList() end
    end
  end)
  ui.sameLine()
  if ui.button('Refresh') then refreshList() end

  if state.active then
    local run = state.active.running
    if run then
      ui.textColored('Running: ' .. run.name .. (run.laps and ('  (' .. run.laps .. ' laps)') or ''), colors.ok)
      if run.conditions then ui.textDisabled('  Real conditions: ' .. run.conditions) end
    end
    if state.active.pending then ui.textColored('Waiting for restart: ' .. state.active.pending.name, colors.head) end
  end
  if state.loadingList then ui.text('Loading...') end
  if state.listError then ui.textColored(state.listError, colors.bad) return end
  if not state.list then
    if not state.loadingList then refreshList() end
    return
  end

  local shown, total = #(state.list.rosters or {}), state.list.total or 0
  ui.textDisabled(shown < total and string.format('%d rosters, the first %d shown: search or pick a series for the others', total, shown)
    or string.format('%d rosters', total))
  ui.childWindow('rosterList', vec2(ui.availableSpaceX(), ui.availableSpaceY()), true, function()
    for _, r in ipairs(state.list.rosters or {}) do
      local label = string.format('%s  (%d cars, %s)##%s', r.name, r.cars or 0, r.category or '?', r.id)
      if ui.selectable(label, state.selectedId == r.id) then loadRoster(r.id) end
      if ui.itemHovered() then ui.setTooltip((r.track or '') .. '\n' .. r.id) end
    end
  end)
end

local function tabGrid()
  if state.loadingRoster then ui.text('Loading...') return end
  if state.rosterError then ui.textColored(state.rosterError, colors.bad) return end
  local r = state.roster
  if not r then ui.text('Pick a race in the Races tab.') return end

  ui.textColored(r.name, colors.head)
  if r.series then ui.textDisabled(r.series) end
  if r.track then
    local t = r.track
    local where = t.folder and (t.folder .. (t.layout and ('/' .. t.layout) or '')) or 'no AC track known'
    ui.text('Track: ' .. (t.name or '?') .. '  [' .. where .. ']')
    if not t.installed then ui.textColored('  Not installed on the server', colors.bad) end
  end
  if r.realLaps then ui.text('Real distance: ' .. r.realLaps .. ' laps') end
  if r.source then ui.textDisabled('Source: ' .. r.source) end
  if r.notes then ui.textWrapped(r.notes) end

  -- Seat booking works on the race loaded on the server (running, or waiting for a restart).
  local bookable = loadedRosterId() == r.id
  local mineBooked = false
  for _, e in ipairs(r.entries or {}) do
    if e.bookedBy and e.bookedBy == myName() then mineBooked = true end
  end
  if bookable then
    ui.textColored('This race is loaded on the server: book a driver to race in their seat (from the next restart).', colors.head)
    if mineBooked then
      if ui.button('Free my seat') then sendCommand('/roster_unseat') refreshSoon() end
      ui.sameLine()
    end
    if ui.button('Who booked what') then sendCommand('/roster_seats') end
  end
  ui.separator()

  -- Booked by number where only one car has it: a driver can be in the grid twice (shared drives).
  local numbers = {}
  for _, e in ipairs(r.entries or {}) do
    if e.number and e.number ~= '' then numbers[e.number] = (numbers[e.number] or 0) + 1 end
  end

  ui.childWindow('grid', vec2(ui.availableSpaceX(), ui.availableSpaceY()), false, function()
    for i, e in ipairs(r.entries or {}) do
      local pos = e.position and ('P' .. e.position) or (e.status or '-')
      local line = string.format('%2d. %-5s #%-3s %s', i, pos, e.number or '', e.driver or '')
      if bookable then
        if e.bookedBy then
          local mine = e.bookedBy == myName()
          ui.textColored(mine and 'Yours ' or 'Taken ', mine and colors.ok or colors.dim)
          if ui.itemHovered() then ui.setTooltip('Booked by ' .. e.bookedBy) end
        else
          if ui.button('Book##seat' .. i, vec2(48, 0)) then
            sendCommand('/roster_seat ' .. (numbers[e.number or ''] == 1 and '#' .. e.number or e.driver or ''))
            refreshSoon()
          end
          if ui.itemHovered() then ui.setTooltip('Race as ' .. (e.driver or '?') .. ' (seat held for your Steam account from the next restart)') end
        end
        ui.sameLine()
      end
      ui.text(line)
      ui.sameLine(bookable and 360 or 300)
      local car = (e.car or '?')
      if e.model then
        local local_ok = folderExists(carsDir .. '/' .. e.model)
        ui.textColored(car, local_ok and colors.ok or colors.bad)
        if ui.itemHovered() then
          ui.setTooltip((e.team or '') .. '\nAC car: ' .. e.model .. (e.skin and ('\nLivery: ' .. e.skin) or '') ..
            (local_ok and '\nInstalled on this PC' or '\nNot installed on this PC'))
        end
      else
        ui.textColored(car .. ' (no AC car known)', colors.bad)
      end
    end
  end)
end

local function tabContent()
  local r = state.roster
  if not r then ui.text('Pick a race in the Races tab.') return end
  ui.textColored(r.name, colors.head)
  ui.textWrapped('The real cars and track are used. Missing ones should be installed; the server only fills them with marked same-class stand-ins if its admin turned that on.')
  ui.separator()

  local missing = missingLocally()
  if #missing == 0 then
    ui.textColored('Everything for this race is installed on this PC.', colors.ok)
  else
    ui.text(#missing .. ' item(s) missing on this PC:')
    if not state.toolRunning then
      if ui.button('Download and install all missing') then runTool(missing) end
      if ui.itemHovered() then
        ui.setTooltip('Direct links are downloaded and installed. Pages that need your login (overtake.gg) open in your browser;\n' ..
          'archives you download there are installed automatically from your Downloads folder.')
      end
    else
      ui.textColored('RosterTool is working - see the log below.', colors.head)
    end
    ui.childWindow('missing', vec2(ui.availableSpaceX(), math.max(120, ui.availableSpaceY() * 0.45)), true, function()
      for i, item in ipairs(missing) do
        ui.text((item.kind == 'track' and 'Track: ' or 'Car: ') .. (item.label or item.folder or '?'))
        ui.sameLine(ui.availableSpaceX() - 70)
        if ui.button('Open##dl' .. i, vec2(70, 0)) then openLink(item.url) end
        if ui.itemHovered() then ui.setTooltip(item.url) end
        -- Other sites to search (servers with an older plugin send no sources).
        local others = {}
        for _, s in ipairs(item.sources or {}) do
          if s.url ~= item.url then table.insert(others, s) end
        end
        if #others > 0 then
          ui.textDisabled('   also try:')
          for j, s in ipairs(others) do
            ui.sameLine()
            if ui.button(s.name .. '##src' .. i .. '_' .. j) then openLink(s.url) end
            if ui.itemHovered() then ui.setTooltip(s.url) end
          end
        end
      end
    end)
  end

  if r.missing and #r.missing > 0 then
    ui.textColored(#r.missing .. ' item(s) missing on the server (admin: install them there too).', colors.bad)
  end
end

local function tabAdmin()
  local r = state.roster
  ui.textWrapped('These send chat commands; the server only accepts them from admins (log in with /admin <password>). Replies appear in the log.')
  ui.separator()
  if r then
    ui.text('Selected: ' .. r.name)

    -- /roster_load options
    ui.setNextItemWidth(140)
    ui.combo('Grid##order', state.loadOrder, ui.ComboFlags.None, function()
      for _, o in ipairs(gridOrders) do
        if ui.selectable(o, state.loadOrder == o) then state.loadOrder = o end
      end
    end)
    ui.sameLine(); ui.setNextItemWidth(50)
    state.loadPercent = ui.inputText('% of real distance##pct', state.loadPercent)
    if ui.itemHovered() then
      ui.setTooltip((r.realLaps and ('Real race: ' .. r.realLaps .. ' laps. ') or '') .. '0 = keep the server\'s race length.')
    end
    if ui.checkbox('Real weather and start time', state.loadWeather) then state.loadWeather = not state.loadWeather end
    ui.sameLine()
    if ui.checkbox('Stand-ins for missing cars', state.loadStandIns) then state.loadStandIns = not state.loadStandIns end
    if ui.itemHovered() then ui.setTooltip('An installed car of the same class takes a missing real car\'s seat, marked as a stand-in.') end

    local pct = tonumber(state.loadPercent)
    if pct and not (pct >= 0 and pct <= 1000) then pct = nil end -- (also "inf" and "nan")
    if ui.button('Load this race (restart needed)') and pct then
      local cmd = ('/roster_load %s %s'):format(r.id, state.loadOrder)
      cmd = cmd .. ' ' .. math.floor(pct) .. '%'
      cmd = cmd .. (state.loadWeather and ' weather' or ' noweather')
      cmd = cmd .. (state.loadStandIns and ' standins' or ' nostandins')
      sendCommand(cmd)
    end
    if not pct then
      ui.sameLine(); ui.textColored('Distance must be a number from 0 to 1000', colors.bad)
    end
    ui.sameLine()
    if ui.button('Show missing on server') then sendCommand('/roster_content ' .. r.id) end
  else
    ui.textDisabled('Pick a race in the Races tab to load it.')
  end
  if ui.button('Undo last load') then sendCommand('/roster_restore') end
  ui.sameLine()
  if ui.button('Status') then sendCommand('/roster_active') end
  ui.separator()

  ui.text('Import an F1 race (real grid and result):')
  ui.setNextItemWidth(70); state.f1Year = ui.inputText('Year##f1', state.f1Year)
  ui.sameLine(); ui.setNextItemWidth(60); state.f1Round = ui.inputText('Round (empty = list)##f1', state.f1Round)
  ui.sameLine()
  if ui.button('Import##f1') then sendCommand(('/roster_f1 %s %s'):format(state.f1Year, state.f1Round)) end

  ui.text('Import a NASCAR race (2017 on):')
  ui.setNextItemWidth(70); state.nascarYear = ui.inputText('Year##ns', state.nascarYear)
  ui.sameLine(); ui.setNextItemWidth(40); state.nascarSeries = ui.inputText('Series 1-3##ns', state.nascarSeries)
  ui.sameLine(); ui.setNextItemWidth(50); state.nascarRace = ui.inputText('Race # (empty = list)##ns', state.nascarRace)
  ui.sameLine()
  if ui.button('Import##ns') then sendCommand(('/roster_nascar %s %s %s'):format(state.nascarYear, state.nascarSeries, state.nascarRace)) end
end

local function tabSettings()
  local base = baseUrl()
  ui.text('Server API: ' .. (base and (base .. '/historicroster') or 'not connected'))
  settings.serverUrl = ui.inputText('Server address override (http://ip:port)', settings.serverUrl)
  settings.toolPath = ui.inputText('RosterTool.exe path override', settings.toolPath)
  ui.text('RosterTool: ' .. (toolPath() or 'not found'))
  ui.text('Your cars folder: ' .. carsDir)
  ui.text('Your tracks folder: ' .. tracksDir)
  if ui.checkbox('Multi-class races: show my class position on screen', settings.classBox) then settings.classBox = not settings.classBox end
  ui.separator()
  local guide = appDir .. '/USER_GUIDE.md'
  if ui.button('Open the user guide') then
    if not try(os, 'openTextFile', guide) then try(os, 'openURL', guide) end
  end
  if ui.itemHovered() then ui.setTooltip(guide) end
end

-- race.ini, when its [HISTORIC_ROSTER] section belongs to the race that's loaded; nil otherwise. Content Manager keeps
-- sections it doesn't know when it writes race.ini for another race, and that race must never get this one's Safety
-- Car or classes. The program writes the race's track and car count there to tell. Offline
-- only: online, race.ini isn't ours. Checked once (AC reads race.ini once, when it starts).
local ourRace = { checked = false, cfg = nil }
local function ourRaceConfig()
  if ourRace.checked then return ourRace.cfg end
  ourRace.checked = true
  local sim = ac.getSim()
  if sim.isOnlineRace then return nil end
  local ok, cfg = try(ac.INIConfig, 'raceConfig')
  if not ok or not cfg then return nil end
  local function str(key)
    local ok2, v = pcall(function() return cfg:get('HISTORIC_ROSTER', key, '') end)
    return ok2 and type(v) == 'string' and v or ''
  end
  if tonumber(str('CARS')) ~= sim.carsCount then return nil end
  local track = str('TRACK'):lower()
  if track == '' then return nil end
  local okId, id = try(ac, 'getTrackID')
  if okId and type(id) == 'string' and id:lower() ~= track then return nil end
  -- The same track and number of cars, but another race: the car in the Safety Car's place is an ordinary one.
  local safety = tonumber(str('SAFETY_CAR'))
  local name = safety and (ac.getDriverName(safety) or ''):lower() or ''
  if name ~= '' and not name:find('safety car', 1, true) then return nil end
  ourRace.cfg = cfg
  return cfg
end

-- ------------------------------------------------------------------ race cars

-- Cars that are in the race. The Safety Car (written by the program as SAFETY_CAR, or named "Safety Car") is not a
-- race car: it isn't racing.
local raceCars = { loaded = false, safety = {} }
local function loadRaceCars()
  raceCars.loaded = true
  local cfg = ourRaceConfig()
  if cfg then
    local ok2, v = pcall(function() return cfg:get('HISTORIC_ROSTER', 'SAFETY_CAR', -1) end)
    if ok2 and tonumber(v) and tonumber(v) >= 0 then raceCars.safety[tonumber(v)] = true end
  end
  for i = 0, ac.getSim().carsCount - 1 do
    local name = (ac.getDriverName(i) or ''):lower()
    if name == 'safety car' or name:find('safety car', 1, true) then raceCars.safety[i] = true end
  end
end
local function isRaceCar(i)
  if not raceCars.loaded then loadRaceCars() end
  return not raceCars.safety[i]
end

-- ------------------------------------------------------------------ classes (multi-class races)
-- For a race with several classes on one grid (LMP, GT, prototypes ...) the program writes [HISTORIC_ROSTER]
-- CLASS_1..n (fastest class first) and CAR_n_CLASS into race.ini. Offline only: online, race.ini isn't ours.
local classes = { loaded = false, list = {}, of = {} }
local function loadClasses()
  classes.loaded = true
  local cfg = ourRaceConfig()
  if not cfg then return end
  local function str(key)
    local ok2, v = pcall(function() return cfg:get('HISTORIC_ROSTER', key, '') end)
    return ok2 and type(v) == 'string' and v ~= '' and v or nil
  end
  -- One class can be spelled in two ways in a race's entries ("SP7", "SP 7"): the program lists it once.
  local function key(name) return (name:upper():gsub('%s+', '')) end
  local known = {}
  for k = 1, 64 do
    local name = str('CLASS_' .. k)
    if not name then break end
    table.insert(classes.list, name)
    known[key(name)] = name
  end
  if #classes.list < 2 then classes.list = {} return end
  for i = 0, ac.getSim().carsCount - 1 do
    local name = str('CAR_' .. i .. '_CLASS')
    classes.of[i] = name and (known[key(name)] or name)
  end
end

local function multiClass()
  if not classes.loaded then loadClasses() end
  return #classes.list > 1
end

-- A car's class ('' for a car without one in a multi-class race).
local function classOf(i)
  if not classes.loaded then loadClasses() end
  return classes.of[i] or ''
end

-- The classes to list: the known ones fastest first, then '' (cars without a class).
local function classGroups()
  local list = {}
  for _, name in ipairs(classes.list) do table.insert(list, name) end
  table.insert(list, '')
  return list
end

-- Race cars sorted by race position.
local function runningOrder()
  local sim = ac.getSim()
  local list = {}
  for i = 0, sim.carsCount - 1 do
    local c = ac.getCar(i)
    if c and field(c, 'isConnected') ~= false and isRaceCar(i) then table.insert(list, c) end
  end
  table.sort(list, function(a, b) return (a.racePosition or 999) < (b.racePosition or 999) end)
  return list
end

-- Laps + track progress, for gaps between cars.
local function distanceRun(c) return (c.lapCount or 0) + (c.splinePosition or 0) end

-- ------------------------------------------------------------------ sessions

-- 'practice', 'qualify' or 'race' (a CSP that can't tell: 'race', as before sessions were told apart).
local function sessionKind()
  local t = tonumber(field(ac.getSim(), 'raceSessionType'))
  if t == 1 then return 'practice' end
  if t == 2 then return 'qualify' end
  if t == nil or t == 3 then return 'race' end
  return 'practice' -- (hotlap, time attack ...: never written by the program; treated as practice)
end

-- Race distance in laps (0 for a timed race or when it can't be told), looked up once per session.
local sessionLaps = { index = -1, laps = 0 }
local function raceLaps()
  local sim = ac.getSim()
  if sessionLaps.index ~= sim.currentSessionIndex then
    sessionLaps.index, sessionLaps.laps = sim.currentSessionIndex, 0
    local ok, s = try(ac, 'getSession', sim.currentSessionIndex)
    local n = ok and s and tonumber(field(s, 'laps')) or 0
    if n <= 0 then
      local cfg = ourRaceConfig()
      if cfg then
        local ok3, v = pcall(function() return cfg:get('HISTORIC_ROSTER', 'RACE_LAPS', 0) end)
        n = ok3 and tonumber(v) or 0
      end
    end
    sessionLaps.laps = n
  end
  return sessionLaps.laps
end

-- One class out of a running order.
local function classOrder(order, name)
  local list = {}
  for _, c in ipairs(order) do if classOf(c.index) == name then table.insert(list, c) end end
  return list
end

-- A car's position in its class (1 = class leader), the cars in the class and the class name; nil when the race
-- has one class.
local function classPosition(order, idx)
  if not multiClass() then return nil end
  local name, pos, n = classOf(idx), nil, 0
  for _, c in ipairs(order) do
    if classOf(c.index) == name then
      n = n + 1
      if c.index == idx then pos = n end
    end
  end
  return pos, n, (name == '' and 'Other' or name)
end

-- Historic Roster's own Safety Car (the module is further down): its phase is read by the Safety Car guard, which
-- leaves it alone while it's out.
local scm = { phase = 'idle', car = nil, since = 0, laps = 0, leaderLap = -1, lastEnd = -1e9, stopped = {}, placeTries = 0 }
-- Over 250 m from the camera: a car moved there isn't seen.
local function hiddenFromCamera(i, pos)
  if pos == nil then return false end
  local ok, cam = try(ac, 'getCameraPosition')
  return ok and cam ~= nil and pos:distance(cam) > 250
end

-- No other car within 25 m of a spot.
local function clearOf(pos, i)
  local sim = ac.getSim()
  for j = 0, sim.carsCount - 1 do
    local other = j ~= i and ac.getCar(j)
    if other and other.position and other.position:distance(pos) < 25 then return false end
  end
  return true
end

-- How far a is ahead of b in track progress, -0.5..0.5.
local function progressDelta(a, b) local d = (a - b) % 1; if d > 0.5 then d = d - 1 end; return d end

local function trackLen() return field(ac.getSim(), 'trackLengthM') or 0 end
local function hasSpline() return trackLen() > 100 end

-- ------------------------------------------------------------------ the Safety Car never races
-- The program can put a Safety Car at the back of the grid of a Historic Roster race. It's Historic Roster's own (see
-- below): until it's sent out, it's parked in its pit box (no AI input), in every session, or Assetto Corsa would race
-- it like any other AI car.
-- Seconds the session has been running for: time spent paused doesn't count.
local raceClock = 0
local safetyGuard = { timer = 0, session = -1, startedAt = nil, parked = {} }

-- Parks it: held where it stands at once (no throttle, so it never pulls away), then, once the session has been
-- running 5 s and the field has left it behind, put straight into its pit box (physics.setCarPosition to the car's
-- pit position). Never with physics.teleportCarTo: that runs AC's own "spawn in the pits" routine, and run during a
-- session it leaves the pit crews standing round the cars out on track. A CSP without setCarPosition or the pit
-- position lets it drive into the pits instead, and holds it there.
-- Held where it stands: no throttle and no top speed. (Never by switching the AI's inputs off: a car that has had
-- them off sits in neutral at full throttle afterwards and never drives off, which is what stopped the Safety Car.)
local function holdCar(i, on)
  local ok = try(physics, 'setAIThrottleLimit', i, on and 0 or 1)
  try(physics, 'setAITopSpeed', i, on and 0 or 1e9)
  return ok
end

local function parkSafetyCar(i, c)
  local p = safetyGuard.parked[i]
  if not p then
    p = { since = raceClock }
    safetyGuard.parked[i] = p
  end
  -- (In its box, not just in the pit lane: it would be left standing where the others drive in.)
  local inPits = field(c, 'isInPit')
  if inPits == nil then inPits = field(c, 'isInPitlane') end
  if not p.moved and not p.driving and not inPits and safetyGuard.startedAt and raceClock - safetyGuard.startedAt > 5 then
    local t = field(c, 'pitTransform')
    local pos = t and field(t, 'position')
    if pos and try(physics, 'setCarPosition', i, pos, field(t, 'look')) then
      p.moved = true
      if vec3 then try(physics, 'setCarVelocity', i, vec3(0, 0, 0)) end
    else
      p.driving = true
      holdCar(i, false)
      try(physics, 'setAIPitStopRequest', i, true)
    end
  end
  -- AC retires an AI car that stands still long enough, and a retired car never drives again: kept from it.
  try(physics, 'preventAIFromRetiring', i)
  -- Driving to the pits: held once it's in its pit box. Otherwise held from the first moment.
  if p.driving and not field(c, 'isInPit') then return end
  holdCar(i, true)
end

local function guardSafetyCar(dt)
  local sim = ac.getSim()
  if sim.isOnlineRace or sim.isReplayActive then return end
  safetyGuard.timer = safetyGuard.timer + dt
  if safetyGuard.timer < 0.5 then return end
  safetyGuard.timer = 0
  if not raceCars.loaded then loadRaceCars() end
  if next(raceCars.safety) == nil then return end

  -- A new session, or a restarted race (back on the grid after it had started): the Safety Car starts afresh. A car
  -- this app holds (no AI input) stays held, and is parked again from wherever the restart put it.
  local restart = safetyGuard.startedAt ~= nil and not sim.isSessionStarted
  if sim.currentSessionIndex ~= safetyGuard.session or restart then
    safetyGuard.session, safetyGuard.startedAt, safetyGuard.parked = sim.currentSessionIndex, nil, {}
  end
  if sim.isSessionStarted and not safetyGuard.startedAt then safetyGuard.startedAt = raceClock end

  -- Only in a Historic Roster race: another race's Safety Car belongs to whatever put it there.
  if not ourRaceConfig() then return end
  for i in pairs(raceCars.safety) do
    local c = ac.getCar(i)
    if c and not (scm.phase ~= 'idle' and scm.car == i) then parkSafetyCar(i, c) end
  end
end

-- ------------------------------------------------------------------ Historic Roster's own Safety Car
-- When the program put a Safety Car on the grid (it waits in its pit box), it comes out as on TV, in any Historic
-- Roster race, from 3 % to 90 % of the race distance and not within 4 minutes of the last one:
--  * when a car has been standing still on the track for 15 s (one out of shot is put back after 8 s, so that's a
--    car that couldn't be), or two cars have been stopped for 8 s at once;
--  * from the moment it's deployed every car is held to VSC_KMH; it's put on the racing line 800 m ahead of the
--    leader (where the camera doesn't see it arrive), and once it's moving it runs at
--    SC_KMH; every car's top speed is held to the car ahead's (so nobody overtakes), cars further back can close up;
--  * once nothing is stopped on the track and the leader has done 2 laps behind it (5 laps at most: a car that can't be
--    cleared doesn't end the race, nor bring the Safety Car out again): "Safety Car in this lap"; it
--    heads for the pits, and when the leader crosses the line the race is green again;
--  * if the Safety Car hasn't got going 10 s after it's put on the track (or the leader is already on it), it goes
--    back to its pit box and the period runs as a virtual Safety Car instead: every car held to VSC_KMH where it is.
local SC_KMH = 130
local VSC_KMH = 160

local function raceLeader()
  local best, bestPos = nil, 999
  for i = 0, ac.getSim().carsCount - 1 do
    local c = ac.getCar(i)
    if c and isRaceCar(i) and (c.racePosition or 0) > 0 and c.racePosition < bestPos then best, bestPos = c, c.racePosition end
  end
  return best
end

local function scMessage(title, text)
  try(ac, 'setMessage', title, text)
end

local function scRelease()
  local sim = ac.getSim()
  for i = 0, sim.carsCount - 1 do try(physics, 'setAITopSpeed', i, 1e9) end
end

local function runSafetyCar(dt)
  local sim = ac.getSim()
  if sim.isOnlineRace or sim.isReplayActive or not hasSpline() then return end
  scm.timer = (scm.timer or 0) + dt
  if scm.timer < 0.5 then return end
  local step = scm.timer
  scm.timer = 0
  if sessionKind() ~= 'race' then
    if scm.phase ~= 'idle' then scRelease() scm.phase = 'idle' end
    return
  end
  if not ourRaceConfig() then return end
  if not raceCars.loaded then loadRaceCars() end
  local scIndex = next(raceCars.safety)
  if scIndex == nil then return end
  if not sim.isSessionStarted then
    -- On the grid (or back on it after a restart): no Safety Car.
    if scm.phase ~= 'idle' then scRelease() end
    scm.phase, scm.stopped, scm.dealt = 'idle', {}, {}
    scm.lastEnd, scm.physicalFailed = -1e9, false -- (what happened in the race before doesn't count)
    return
  end
  local leader = raceLeader()
  if not leader then return end
  local now, len, laps = raceClock, trackLen(), raceLaps()
  local progress = laps > 0 and ((leader.lapCount or 0) + (leader.splinePosition or 0)) / laps or 0

  -- Cars stopped out on the track (not the ones retiring into the pits as in real life).
  local onTrack, anywhere = 0, 0
  scm.dealt = scm.dealt or {} -- cars still stopped when the last Safety Car period ended
  local order = {}
  for i = 0, sim.carsCount - 1 do
    local c = ac.getCar(i)
    if c and isRaceCar(i) and not field(c, 'isInPitlane') and not field(c, 'isRaceFinished') then
      scm.stopped[i] = (c.speedKmh or 0) < 5 and (scm.stopped[i] or 0) + step or 0
      if scm.stopped[i] == 0 then scm.dealt[i] = nil end
      if scm.stopped[i] > 8 and not scm.dealt[i] then anywhere = anywhere + 1 end
      if scm.stopped[i] > 15 and not scm.dealt[i] and (field(c, 'wheelsOutside') or 0) < 3 then onTrack = onTrack + 1 end
      table.insert(order, { i = i, c = c, run = (c.lapCount or 0) + (c.splinePosition or 0) })
    else
      scm.stopped[i] = 0
    end
  end
  local sc = ac.getCar(scIndex)

  if scm.phase == 'idle' then
    if sc and progress > 0.03 and progress < 0.9 and now - scm.lastEnd > 240 and (onTrack >= 1 or anywhere >= 2) then
      scm.phase, scm.car, scm.since, scm.laps, scm.leaderLap, scm.placeTries = 'out', scIndex, now, 0, leader.lapCount or 0, 0
      scm.going, scm.virtual = false, false
      if scm.physicalFailed then
        -- The Safety Car car didn't work out once this race: virtual from the start (no car on the track for the
        -- field to run into).
        scm.phase, scm.virtual, scm.car, scm.placedAt = 'lead', true, nil, now
        scMessage('VIRTUAL SAFETY CAR', 'Virtual Safety Car: hold your gap.')
      else
        scMessage('SAFETY CAR', 'Safety Car deployed: no overtaking.')
      end
    end
    return
  end

  if scm.phase == 'out' then
    -- Onto the racing line ahead of the leader, where the camera doesn't see it arrive (after 10 s, anywhere clear).
    scm.placeTries = scm.placeTries + 1
    -- (On a short oval 800 m ahead is behind him: never more than 40 % of the lap.)
    local lead = math.min(800, len * 0.4)
    local ok, pos = try(ac, 'trackProgressToWorldCoordinate', ((leader.splinePosition or 0) + lead / len) % 1)
    if ok and pos and (hiddenFromCamera(scIndex, pos) or scm.placeTries > 20) and clearOf(pos, scIndex) then
      safetyGuard.parked[scIndex] = nil
      holdCar(scIndex, false)
      try(physics, 'setAINoInput', scIndex, false) -- (in case an older version held it that way)
      try(physics, 'setAIPitStopRequest', scIndex, false)
      if try(physics, 'setCarPosition', scIndex, pos, nil) then
        -- Already rolling along the racing line (an AI car placed at a standstill out of its pit box can sit there).
        local ok2, ahead = try(ac, 'trackProgressToWorldCoordinate', ((leader.splinePosition or 0) + (lead + 20) / len) % 1)
        local dir = ok2 and ahead and ahead:clone():sub(pos) or nil
        if dir and dir:length() > 1 then
          try(physics, 'setCarVelocity', scIndex, dir:normalize():scale(SC_KMH / 3.6 * 0.6))
        else
          try(physics, 'setCarVelocity', scIndex, vec3(0, 0, 0))
        end
      end
      try(physics, 'awakeCar', scIndex)
      try(physics, 'setCarAutoShifter', scIndex, true)
      try(physics, 'engageGear', scIndex, 1)
      try(physics, 'setAILevel', scIndex, 1)
      scm.phase, scm.placedAt, scm.going, scm.virtual = 'lead', now, false, false
    elseif scm.placeTries > 60 then
      -- 30 s without a clear spot (a full grid on a short track): virtual instead.
      scm.phase, scm.virtual, scm.car, scm.placedAt = 'lead', true, nil, now
      scMessage('VIRTUAL SAFETY CAR', 'Virtual Safety Car: hold your gap.')
    end
  end
  if sc and not scm.virtual and scm.phase ~= 'green' then try(physics, 'preventAIFromRetiring', scIndex) end
  if scm.phase == 'lead' and not scm.virtual and sc then
    if (sc.speedKmh or 0) > 30 then scm.going, scm.stillSince = true, nil end
    -- (Neutral, below walking pace: into first, as it was seen sitting at 9000 rpm in neutral.)
    if field(sc, 'gear') == 0 and (sc.speedKmh or 0) < 20 then try(physics, 'engageGear', scIndex, 1) end
    if scm.going and (sc.speedKmh or 0) < 5 then
      scm.stillSince = scm.stillSince or now
      if now - scm.stillSince > 4 then
        scm.going = false
        scm.placedAt = now - 11 -- (handed over to the "didn't get going" fallback below)
      end
    else
      scm.stillSince = nil
    end
    if not scm.going then
      try(physics, 'setAINoInput', scIndex, false)
      try(physics, 'setAIStopCounter', scIndex, 0)
      try(physics, 'setAITimeToStart', scIndex, 0)
      try(physics, 'setAIPitStopRequest', scIndex, false)
      try(physics, 'awakeCar', scIndex)
    end
    local leaderOnIt = now - (scm.placedAt or now) > 1
      and progressDelta(sc.splinePosition or 0, leader.splinePosition or 0) * len < 150
    if not scm.going and (now - (scm.placedAt or now) > 10 or leaderOnIt) then
      -- It isn't moving: back to its pit box (the guard parks it once it isn't ours), and a virtual Safety Car.
      scm.virtual, scm.car, scm.physicalFailed = true, nil, true
      try(physics, 'setAITopSpeed', scIndex, 1e9)
      scMessage('VIRTUAL SAFETY CAR', 'Virtual Safety Car: hold your gap.')
    end
  end

  if scm.phase == 'green' then
    -- Racing again; the Safety Car heads into its pit box, where the guard parks it.
    if not sc or field(sc, 'isInPit') or now - scm.since > 90 then scm.phase = 'idle' end
    return
  end

  -- The field behind it, in running order (by race position: a car stalled on the grid is on lap 0 at the end of the
  -- track, ahead of the leader by distance): no overtaking (each car held to the car ahead's speed), closing up.
  table.sort(order, function(a, b) return (a.c.racePosition or 999) < (b.c.racePosition or 999) end)
  -- (Until it's moving, and as a virtual Safety Car: every car held to VSC_KMH where it is.)
  local queue = scm.going and not scm.virtual
  if not queue then
    for _, r in ipairs(order) do try(physics, 'setAITopSpeed', r.i, VSC_KMH) end
  end
  for k, r in ipairs(queue and order or {}) do
    local cap = SC_KMH + 70
    local toSc = sc and progressDelta(sc.splinePosition or 0, r.c.splinePosition or 0) * len
    if k == 1 then
      if toSc and toSc < 120 then cap = SC_KMH end -- (also once he has passed it)
    else
      local ahead = order[k - 1]
      if (ahead.run - r.run) * len < 60 then cap = math.max((ahead.c.speedKmh or SC_KMH) + 5, 60) end
      if toSc and toSc > 0 and toSc < 120 then cap = math.min(cap, SC_KMH) end
    end
    try(physics, 'setAITopSpeed', r.i, cap)
  end
  if sc and scm.phase ~= 'out' and not scm.virtual then try(physics, 'setAITopSpeed', scIndex, SC_KMH) end

  -- Already in its box on the lap in: it stays there.
  if scm.phase == 'in' and sc and not scm.virtual and field(sc, 'isInPit') then holdCar(scIndex, true) end
  -- Laps behind it, and back to green.
  if (leader.lapCount or 0) > scm.leaderLap then scm.laps, scm.leaderLap = scm.laps + 1, leader.lapCount or 0 end
  if scm.phase == 'lead' and scm.laps >= 2 and (onTrack == 0 or scm.laps >= 5) then
    scm.phase, scm.inLap = 'in', leader.lapCount or 0
    scMessage(scm.virtual and 'VIRTUAL SAFETY CAR' or 'SAFETY CAR', scm.virtual and 'Virtual Safety Car ending.' or 'Safety Car in this lap.')
  elseif scm.phase == 'in' then
    if sc and not scm.virtual and (sc.splinePosition or 0) > 0.85 then try(physics, 'setAIPitStopRequest', scIndex, true) end
    if (leader.lapCount or 0) > scm.inLap then
      scRelease()
      if not scm.virtual then try(physics, 'setAIPitStopRequest', scIndex, true) end
      scm.phase, scm.since, scm.lastEnd = scm.virtual and 'idle' or 'green', now, now
      scm.virtual = false
      for i, t in pairs(scm.stopped) do if t > 0 then scm.dealt[i] = true end end
      scMessage('GREEN FLAG', 'Racing resumes.')
    end
  end
end

function script.update(dt)
  raceClock = raceClock + dt
  -- Every offline session.
  pcall(guardSafetyCar, dt)
  pcall(runSafetyCar, dt)
end

-- Class standings, in a multi-class race: every class in its running order, with the overall place and laps down.
local function tabClasses()
  local order = runningOrder()
  ui.textDisabled('Positions within each class.')
  ui.childWindow('classOrder', vec2(ui.availableSpaceX(), ui.availableSpaceY()), false, function()
    for _, name in ipairs(classGroups()) do
      local g = classOrder(order, name)
      if #g > 0 then
        ui.textColored(string.format('%s  (%d car%s)', name == '' and 'Other' or name, #g, #g == 1 and '' or 's'), colors.head)
        for k, c in ipairs(g) do
          local down = k > 1 and math.floor(distanceRun(g[1]) - distanceRun(c)) or 0
          local label = string.format('P%-3d %s   (P%d overall%s)##cl%d', k, ac.getDriverName(c.index) or '?', c.racePosition or 0,
            down >= 1 and string.format(', +%d lap%s', down, down == 1 and '' or 's') or '', c.index)
          ui.selectable(label, c.index == 0)
        end
        ui.separator()
      end
    end
  end)
end

-- While you drive a multi-class race: your class, class position and overall place, top centre.
local function drawClassBox()
  local c = ac.getCar(0)
  if not c then return end
  local pos, n, name = classPosition(runningOrder(), 0)
  if not pos then return end
  local text = string.format('%s  P%d / %d   ·   P%d overall', name, pos, n, c.racePosition or 0)
  local size = ac.getUI().windowSize
  local w = 24 + #text * 9
  local x, y = (size.x - w) / 2, 12
  ui.drawRectFilled(vec2(x, y), vec2(x + w, y + 32), rgbm(0, 0, 0, 0.55), 4)
  drawText(text, 17, vec2(x + 12, y + 6), rgbm(1, 1, 1, 1))
end

-- On-screen caption: your class position, top centre, in a multi-class race you drive. (The name is the one the
-- manifest's IN_GAME callback uses.)
function script.watchOverlay()
  if ac.getSim().isReplayActive then return end
  if settings.classBox and multiClass() then drawClassBox() end
end

-- ------------------------------------------------------------------ window

function script.windowMain(dt)
  ui.tabBar('historicRosterTabs', function()
    if multiClass() then ui.tabItem('Classes', tabClasses) end
    ui.tabItem('Races', tabRaces)
    ui.tabItem('Grid', tabGrid)
    ui.tabItem('Get content', tabContent)
    ui.tabItem('Admin', tabAdmin)
    ui.tabItem('Settings', tabSettings)
  end)

  -- Log of server replies and RosterTool output.
  if #state.log > 0 then
    ui.separator()
    ui.childWindow('log', vec2(ui.availableSpaceX(), 110), true, function()
      for i = math.max(1, #state.log - 60), #state.log do ui.textWrapped(state.log[i]) end
      -- (Only for new lines, so you can scroll up in between.)
      if state.logGrew and ui.setScrollHereY then ui.setScrollHereY(1) end
      state.logGrew = false
    end)
  end
end
