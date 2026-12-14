const { DatabaseSync } = require('node:sqlite');
const p = process.argv[2];
// Pass "empty" as the third argument to create the same schema without the
// two basalt rows (forces the INSERT path in the preset probe).
const empty = process.argv[3] === 'empty';
const db = new DatabaseSync(p);
db.exec('PRAGMA page_size=4096');
db.exec('PRAGMA journal_mode=WAL');
db.exec(`CREATE TABLE \`user_provider\` (
  \`provider_id\` text PRIMARY KEY NOT NULL,
  \`preset_provider_id\` text,
  \`name\` text NOT NULL,
  \`logo_key\` text,
  \`endpoint_configs\` text,
  \`default_chat_endpoint\` text,
  \`api_keys\` text DEFAULT '[]',
  \`auth_config\` text,
  \`provider_settings\` text,
  \`is_enabled\` integer DEFAULT false NOT NULL,
  \`order_key\` text NOT NULL,
  \`created_at\` integer NOT NULL,
  \`updated_at\` integer NOT NULL
)`);
db.exec(`CREATE TABLE \`user_model\` (
  \`id\` text PRIMARY KEY NOT NULL,
  \`provider_id\` text NOT NULL,
  \`model_id\` text NOT NULL,
  \`preset_model_id\` text,
  \`name\` text,
  \`description\` text,
  \`group\` text,
  \`capabilities\` text,
  \`input_modalities\` text,
  \`output_modalities\` text,
  \`endpoint_types\` text,
  \`context_window\` integer,
  \`max_input_tokens\` integer,
  \`max_output_tokens\` integer,
  \`supports_streaming\` integer,
  \`reasoning\` text,
  \`parameters\` text,
  \`pricing\` text,
  \`is_enabled\` integer DEFAULT true NOT NULL,
  \`is_hidden\` integer DEFAULT false NOT NULL,
  \`is_deprecated\` integer DEFAULT false NOT NULL,
  \`order_key\` text NOT NULL,
  \`notes\` text,
  \`created_at\` integer NOT NULL,
  \`updated_at\` integer NOT NULL,
  \`input_modalities_explicit\` integer DEFAULT false NOT NULL,
  \`custom_parameters\` text,
  FOREIGN KEY (\`provider_id\`) REFERENCES \`user_provider\`(\`provider_id\`) ON UPDATE no action ON DELETE cascade,
  CONSTRAINT "user_model_custom_config_check" CHECK("user_model"."preset_model_id" IS NOT NULL OR ("user_model"."name" IS NOT NULL AND "user_model"."capabilities" IS NOT NULL AND "user_model"."supports_streaming" IS NOT NULL))
)`);
const pid = '171be41b-a7ff-4b90-813e-b09ad9064d91';
if (!empty) {
  db.prepare('INSERT INTO user_provider (provider_id, preset_provider_id, name, logo_key, endpoint_configs, default_chat_endpoint, api_keys, auth_config, provider_settings, is_enabled, order_key, created_at, updated_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)')
    .run(pid, null, 'basalt', null,
      '{"openai-chat-completions":{"baseUrl":"http://127.0.0.1:8081/v1"}}',
      'openai-chat-completions',
      '[{"id":"250d7014-4410-461e-b0ee-3f89054e9635","key":"local","isEnabled":true}]',
      '{"type":"api-key"}', null, 1, 'Zz', 1797217077857, 1797217077857);
  // The BROKEN state auto-refresh leaves behind: text-only, no reasoning.
  db.prepare('INSERT INTO user_model (id, provider_id, model_id, preset_model_id, name, description, "group", capabilities, input_modalities, output_modalities, endpoint_types, context_window, max_input_tokens, max_output_tokens, supports_streaming, reasoning, parameters, pricing, is_enabled, is_hidden, is_deprecated, order_key, notes, created_at, updated_at, input_modalities_explicit, custom_parameters) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)')
    .run(pid + '::Qwen4-35B-A3B', pid, 'Qwen4-35B-A3B', null, 'Qwen4-35B-A3B', null, 'Qwen4',
      '["function-call"]', '["text"]', null, '["openai-chat-completions"]',
      null, null, null, 1, null, null, null, 1, 0, 0, 'a0', null,
      1797217085960, 1797217085960, 0, null);
}
db.close();
console.log((empty ? 'empty fixture' : 'fixture') + ' written: ' + p);