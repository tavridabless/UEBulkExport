local reportPath = os.getenv("UEBULKEXPORT_GAUNTLET_REPORT")
local token = os.getenv("UEBULKEXPORT_GAUNTLET_TOKEN")
local actorClass = os.getenv("UEBULKEXPORT_GAUNTLET_ACTOR_CLASS")
local levelObject = os.getenv("UEBULKEXPORT_GAUNTLET_LEVEL_OBJECT")
local completed = false

if reportPath and token and actorClass and levelObject then
    local prefix = actorClass .. " " .. levelObject .. ":PersistentLevel."
    LoopAsync(500, function()
        if completed then return true end
        ExecuteInGameThread(function()
            if completed then return end
            for _, actor in ipairs(FindAllOf(actorClass) or {}) do
                if actor:IsValid() then
                    local name = actor:GetFullName()
                    if name:sub(1, #prefix) == prefix then
                        local temporary = reportPath .. ".partial"
                        local report = assert(io.open(temporary, "w"))
                        assert(report:write(token, "\n", name, "\n"))
                        assert(report:close())
                        assert(os.rename(temporary, reportPath))
                        completed = true
                        print("[UEBulkExportRuntimeProbe] Loaded actor " .. name .. "\n")
                        break
                    end
                end
            end
        end)
        return false
    end)
end
