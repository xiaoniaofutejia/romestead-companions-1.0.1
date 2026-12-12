luanet.load_assembly("Romestead")
local connection = luanet.import_type("Candide.Multiplayer.Services.ConnectService").State
if not connection.IsClientHosting or not connection.Config or connection.Config.Offline then
    return "Host an online world before loading the AI panel."
end

luanet.load_assembly("System.Private.CoreLib")
local app = luanet.import_type("System.AppContext")
local assembly = luanet.import_type("System.Reflection.Assembly")
local panel = assembly.LoadFrom(app.BaseDirectory .. "RomesteadAI/RomesteadPanel.dll")
local loader = panel:GetType("RomesteadPanel.ClientLoader")
if not loader then
    return "An older AI panel is already loaded. Restart this client to update it."
end
return loader:GetMethod("OpenForHost"):Invoke(nil, nil)
