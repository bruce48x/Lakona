-- Offline, in-place migration of a single Lakona Membership key.
-- Stop all processes first. Use the exact key for this environment.
if #KEYS ~= 1 then return redis.error_reply('Expected one Lakona Membership key.') end
local key = KEYS[1]
local marker = redis.call('HGET', key, 'schema')
if marker == '2' then return 0 end

local function positive(value)
  return value and string.match(value, '^[1-9]%d*$')
    and (#value < 19 or (#value == 19 and value <= '9223372036854775807'))
end
local cluster = redis.call('HGET', key, 'cluster')
local version = redis.call('HGET', key, 'version')
if marker ~= '1' or not cluster or #cluster ~= 32 or not string.match(cluster, '^%x+$')
   or (version ~= '0' and not positive(version))
   or not positive(redis.call('HGET', key, 'next_generation')) then
  return redis.error_reply('Incompatible Lakona Membership key. Expected schema 1.')
end

-- Check all rows before mutating the hash. Preserve full Int64 precision.
local floors = {}
for _, field in ipairs(redis.call('HKEYS', key)) do
  local prefix = string.sub(field, 1, 2)
  local id = string.sub(field, 3)
  if prefix == 'h|' or (prefix == 'g|' and redis.call('HEXISTS', key, 'p|' .. id) == 0) then
    return redis.error_reply('Partial Lakona Membership installation. Inspect the key.')
  end
  if prefix == 'p|' then
    local node, incarnation = string.match(id, '^([%w_%-]+):(%x+)$')
    local generation = redis.call('HGET', key, 'g|' .. id)
    if not node or #incarnation ~= 32 or not positive(generation) then
      return redis.error_reply('Invalid Lakona Membership row or generation.')
    end
    local last = floors[node]
    if not last or #generation > #last or (#generation == #last and generation > last) then
      floors[node] = generation
    end
  end
end
for node, generation in pairs(floors) do
  redis.call('HSET', key, 'h|' .. node, generation)
end
redis.call('HSET', key, 'schema', '2')
return 1
