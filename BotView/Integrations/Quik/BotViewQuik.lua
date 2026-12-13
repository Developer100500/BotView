-- Load the stock bridge and register BotView's bounded request handlers.
local root = getScriptPath()
local originalPreload = package.preload["qsfunctions"]

package.preload["qsfunctions"] = function()
    local stock = assert(loadfile(root .. "\\qsfunctions.lua"))()
    local extend = assert(loadfile(root .. "\\BotViewQuikFunctions.lua"))()
    extend(stock)
    return stock
end

dofile(root .. "\\QuikSharp.lua")
package.preload["qsfunctions"] = originalPreload
