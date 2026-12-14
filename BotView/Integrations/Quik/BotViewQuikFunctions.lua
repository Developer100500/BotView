-- Registers versioned candle, capacity and account reads on the stock QUIKSharp bridge.
return function(api)
    local json = require("dkjson")
    local sources = {}
    local EMPTY_ARRAY = { __jsontype = "array" }
    local max_pagesize = 512
    local max_sources = 32
    local stock_candles = api.get_candles
    local stock_param = api.getParamEx2

    -- Returns one candle from source at the native one-based index.
    local function candle(source, index)
        local stamp = source:T(index)
        if not stamp then return nil end
        return { datetime = stamp, open = source:O(index), high = source:H(index),
            low = source:L(index), close = source:C(index), volume = source:V(index) }
    end

    -- Finds the first index at or beyond an exchange-local exclusive boundary.
    local function end_before(source, boundary)
        local low, high = 1, source:Size() + 1
        while low < high do
            local mid = math.floor((low + high) / 2)
            local d = source:T(mid)
            if not d then return 0 end
            local key = string.format("%04d%02d%02d%02d%02d%02d", d.year, d.month, d.day, d.hour, d.min, d.sec)
            if key < boundary then low = mid + 1 else high = mid end
        end
        return low - 1
    end

    -- Expires an idle source and enforces a finite number of Lua data sources.
    local function evict(now, reserve)
        local total, oldest, oldest_time = 0, nil, nil
        for key, entry in pairs(sources) do
            if now - entry.used >= 120 then
                entry.source:Close()
                sources[key] = nil
            else
                total = total + 1
                if oldest_time == nil or entry.used < oldest_time then
                    oldest, oldest_time = key, entry.used
                end
            end
        end
        if reserve and total >= max_sources then
            sources[oldest].source:Close()
            sources[oldest] = nil
        end
    end

    -- Reads a bounded page for class, security, interval and optional exclusive timestamp.
    function api.get_candles(msg)
        local class, sec, interval, before, count = msg.data:match("^BV1~([^~|]+)~([^~|]+)~(%d+)~(%d*)|0|0|(%d+)$")
        if not class then return stock_candles(msg) end
        local key = class .. "|" .. sec .. "|" .. interval
        local now = os.time()
        evict(now, false)
        local entry = sources[key]
        if not entry then
            evict(now, true)
            local ds, reason = CreateDataSource(class, sec, tonumber(interval))
            assert(ds, reason)
            ds:SetEmptyCallback()
            entry = { source = ds, used = now }
            sources[key] = entry
        end
        entry.used = now
        local source = entry.source
        local last = before == "" and source:Size() or end_before(source, before)
        local rows = setmetatable({}, EMPTY_ARRAY)
        local start = math.max(1, last - math.min(tonumber(count), max_pagesize) + 1)

        for i = start, last do
            rows[#rows + 1] = candle(source, i)
        end
        msg.data = rows
        return msg
    end

    -- Reads a trading account's holdings, preferring client rows to main-account rows.
    local function futures_holdings(args)
        local firm, account = args:match("^([^~|]+)~([^~|]+)$")
        assert(firm, "Invalid futures holdings request")
        local rows = setmetatable({}, EMPTY_ARRAY)
        local selected = {}
        local table_name = "futures_client_holding"

        for i = 0, getNumberOf(table_name) - 1 do
            local holding = getItem(table_name, i)
            local quantity = holding and tonumber(holding.totalnet)
            if quantity and holding.sec_code and holding.firmid == firm and holding.trdaccid == account then
                local kind = tonumber(holding.type) or 0
                local previous = selected[holding.sec_code]
                if (kind == 0 or kind == 1 or kind == 2) and (not previous or kind > previous.kind) then
                    selected[holding.sec_code] = { kind = kind, quantity = quantity, average = tonumber(holding.avrposnprice) or 0 }
                end
            end
        end

        for security, holding in pairs(selected) do
            if holding.quantity ~= 0 and getSecurityInfo("SPBFUT", security) then
                rows[#rows + 1] = { Security = security, Quantity = holding.quantity, AveragePrice = holding.average }
            end
        end

        return json.encode(rows)
    end

    -- Routes extension requests through the typed parameter RPC.
    function api.getParamEx2(msg)
        local class, sec, operation, args = msg.data:match("^([^|]+)|([^|]+)|BV1~([^~|]+)~?(.*)$")
        if not class then return stock_param(msg) end

        local result = -1
        if operation == "VERSION" then
            result = 1
        elseif operation == "RELEASE" then
            local key = class .. "|" .. sec .. "|" .. args
            local entry = sources[key]
            if entry then
                entry.source:Close()
                sources[key] = nil
            end
            result = 1
        elseif operation == "CAPACITY" then
            local client, account, price, side, market = args:match("^([^~|]+)~([^~|]+)~([%d%.]+)~([BS])~([01])$")
            assert(client, "Invalid capacity request")
            local lots = CalcBuySell(class, sec, client, account, tonumber(price), side == "B", market == "1")
            result = tonumber(lots) or -1
        elseif operation == "FUTURES_HOLDINGS" then
            local rows = futures_holdings(args)
            msg.data = { param_type = "3", param_value = rows, param_image = "", result = "1" }
            return msg
        end
        msg.data = { param_type = "1", param_value = tostring(result), param_image = tostring(result), result = "1" }
        return msg
    end
end
