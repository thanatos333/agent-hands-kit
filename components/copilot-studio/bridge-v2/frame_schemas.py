# Generated from the live v1 tools/list (2026-12-21) with the v2 rename map.
# Frame tool schemas/descriptions for gateway_v2.py. sc_ names are kept
# (SolidCraft exists only on this PC; the namespace cannot collide).
FRAME_SCHEMAS = {'win_capture_area': {'description': "Lightweight JPEG win_capture_area of a window's client area (process) or a "
                                     "screen rect 'x,y,w,h', downscaled\n"
                                     'by `scale`. Pixels in the returned image can be passed to '
                                     "win_click_at(space='shot').",
                      'inputSchema': {'additionalProperties': False,
                                      'properties': {'process': {'default': '', 'type': 'string'},
                                                     'quality': {'default': 60, 'type': 'integer'},
                                                     'rect': {'default': '', 'type': 'string'},
                                                     'scale': {'default': 0.5, 'type': 'number'}},
                                      'type': 'object'}},
 'win_click_at': {'description': "Click a coordinate (for games / apps without UI elements). space: 'client' = pixels "
                                 'inside the\n'
                                 "process window's client area, 'shot' = pixel in the last win_capture_area() image "
                                 "(scale handled), 'screen' =\n"
                                 'physical screen pixels. process: e.g. GenshinImpact (brought to front first). '
                                 'guard=True refuses\n'
                                 'if the window shows gacha/purchase/sell/delete words.',
                  'inputSchema': {'additionalProperties': False,
                                  'properties': {'button': {'default': 'left', 'type': 'string'},
                                                 'count': {'default': 1, 'type': 'integer'},
                                                 'guard': {'default': True, 'type': 'boolean'},
                                                 'process': {'default': '', 'type': 'string'},
                                                 'space': {'default': 'client', 'type': 'string'},
                                                 'x': {'type': 'number'},
                                                 'y': {'type': 'number'}},
                                  'required': ['x', 'y'],
                                  'type': 'object'}},
 'win_click_text': {'description': 'Find visible text by OCR in the process window and click its center in the same '
                                   'call (no item\n'
                                   'numbers that can go stale).',
                    'inputSchema': {'additionalProperties': False,
                                    'properties': {'guard': {'default': True, 'type': 'boolean'},
                                                   'index': {'default': 0, 'type': 'integer'},
                                                   'lang': {'default': 'ja-JP', 'type': 'string'},
                                                   'process': {'default': '', 'type': 'string'},
                                                   'text': {'type': 'string'}},
                                    'required': ['text'],
                                    'type': 'object'}},
 'win_cursor_state': {'description': 'Is the mouse cursor visible or captured by a game? Returns visibility, position '
                                     'and clip rect.\n'
                                     'Hidden+clipped cursor = mouse moves turn the camera; visible = UI mode (Alt in '
                                     'Genshin).',
                      'inputSchema': {'additionalProperties': False, 'properties': {}, 'type': 'object'}},
 'win_desktop_lease': {'description': "Desktop lease: 'status' (who holds it), 'acquire' (exclusive for ttl_seconds, "
                                      'max 3600),\n'
                                      "'release', 'force_release' (only when the user said nobody else is using the "
                                      'desktop).',
                       'inputSchema': {'additionalProperties': False,
                                       'properties': {'action': {'default': 'status', 'type': 'string'},
                                                      'ttl_seconds': {'default': 600, 'type': 'integer'}},
                                       'type': 'object'}},
 'win_emergency_stop': {'description': "'stop' = release everything and refuse all input; 'resume' = allow input again "
                                       '(only when the user\n'
                                       "agreed); 'status'. The user can also press Ctrl+Alt+F12 on the PC to stop.",
                        'inputSchema': {'additionalProperties': False,
                                        'properties': {'action': {'default': 'status', 'type': 'string'}},
                                        'type': 'object'}},
 'win_find_on_screen': {'description': "Screen recognition. mode: 'text' (OCR find `text`), 'image' (template_file PNG "
                                       "match), 'pixel'\n"
                                       "(color at screen x,y), 'histogram' (dominant colors of region 'x,y,w,h'), "
                                       "'ocr' (all OCR lines of the\n"
                                       'process window or region). Results are screen coordinates.',
                        'inputSchema': {'additionalProperties': False,
                                        'properties': {'lang': {'default': 'ja-JP', 'type': 'string'},
                                                       'mode': {'type': 'string'},
                                                       'process': {'default': '', 'type': 'string'},
                                                       'region': {'default': '', 'type': 'string'},
                                                       'template_file': {'default': '', 'type': 'string'},
                                                       'text': {'default': '', 'type': 'string'},
                                                       'x': {'default': 0, 'type': 'integer'},
                                                       'y': {'default': 0, 'type': 'integer'}},
                                        'required': ['mode'],
                                        'type': 'object'}},
 'win_input_sequence': {'description': 'Run timed input steps server-side in ONE call (no model latency between '
                                       'steps). Steps are\n'
                                       'desktop-agent sequence steps, e.g. {"do":"hold","key":"w","ms":3000},\n'
                                       '{"do":"move","relative":true,"x":600,"y":0}, {"do":"key","key":"e"}, '
                                       '{"do":"wait","ms":200}.\n'
                                       'Use "delay" to start a step later. asynchronous=True starts a plan and returns '
                                       'at once\n'
                                       '(overlapping holds, e.g. w + shift); call win_release_all() to s',
                        'inputSchema': {'additionalProperties': False,
                                        'properties': {'asynchronous': {'default': False, 'type': 'boolean'},
                                                       'process': {'default': '', 'type': 'string'},
                                                       'steps': {'items': {}, 'type': 'array'}},
                                        'required': ['steps'],
                                        'type': 'object'}},
 'win_key_down_up': {'description': "Press (action='down') or release (action='up') one key without the other (for "
                                    'combos). Always\n'
                                    'release afterwards; win_release_all() frees everything.',
                     'inputSchema': {'additionalProperties': False,
                                     'properties': {'action': {'type': 'string'},
                                                    'key': {'type': 'string'},
                                                    'process': {'default': '', 'type': 'string'}},
                                     'required': ['key', 'action'],
                                     'type': 'object'}},
 'win_key_hold': {'description': 'Hold a key for ms milliseconds (server-side precise timer), then release. key: name '
                                 "('w', 'shift',\n"
                                 "'space'), 'vk:0x57', or scan code 'scan:0x11' (scan codes work in DirectInput "
                                 'games). Max 15000 ms.',
                  'inputSchema': {'additionalProperties': False,
                                  'properties': {'key': {'type': 'string'},
                                                 'ms': {'type': 'integer'},
                                                 'process': {'default': '', 'type': 'string'}},
                                  'required': ['key', 'ms'],
                                  'type': 'object'}},
 'win_list_dir': {'description': 'List a folder on the PC (names, sizes for files).',
                  'inputSchema': {'additionalProperties': False,
                                  'properties': {'path': {'type': 'string'}},
                                  'required': ['path'],
                                  'type': 'object'}},
 'win_mouse_button': {'description': "Mouse button without moving: action 'down', 'up' or 'hold' (down, wait ms, up). "
                                     'Use for charged\n'
                                     'attacks (left hold) or aiming (right hold).',
                      'inputSchema': {'additionalProperties': False,
                                      'properties': {'action': {'default': 'hold', 'type': 'string'},
                                                     'button': {'default': 'left', 'type': 'string'},
                                                     'ms': {'default': 500, 'type': 'integer'},
                                                     'process': {'default': '', 'type': 'string'}},
                                      'type': 'object'}},
 'win_mouse_drag': {'description': 'Drag from (x1,y1) to (x2,y2) (map panning, sliders). Coordinates as in click_at.',
                    'inputSchema': {'additionalProperties': False,
                                    'properties': {'button': {'default': 'left', 'type': 'string'},
                                                   'process': {'default': '', 'type': 'string'},
                                                   'space': {'default': 'client', 'type': 'string'},
                                                   'x1': {'type': 'number'},
                                                   'x2': {'type': 'number'},
                                                   'y1': {'type': 'number'},
                                                   'y2': {'type': 'number'}},
                                    'required': ['x1', 'y1', 'x2', 'y2'],
                                    'type': 'object'}},
 'win_mouse_move_relative': {'description': 'Raw relative mouse move (game camera). x>0 turns right, y>0 looks down. '
                                            'For Genshin x=600 is about\n'
                                            '20-25 degrees. Split into `steps` parts sent interval_ms apart for a '
                                            'smooth turn.',
                             'inputSchema': {'additionalProperties': False,
                                             'properties': {'interval_ms': {'default': 10, 'type': 'integer'},
                                                            'process': {'default': '', 'type': 'string'},
                                                            'steps': {'default': 20, 'type': 'integer'},
                                                            'x': {'type': 'integer'},
                                                            'y': {'default': 0, 'type': 'integer'}},
                                             'required': ['x'],
                                             'type': 'object'}},
 'win_powershell': {'description': 'Run a PowerShell command on the PC and return its output (stdout+stderr, '
                                   'truncated).',
                    'inputSchema': {'additionalProperties': False,
                                    'properties': {'command': {'type': 'string'},
                                                   'timeout_seconds': {'default': 60, 'type': 'integer'}},
                                    'required': ['command'],
                                    'type': 'object'}},
 'win_read_file': {'description': 'Read a UTF-8 text file from the PC.',
                   'inputSchema': {'additionalProperties': False,
                                   'properties': {'max_chars': {'default': 8000, 'type': 'integer'},
                                                  'path': {'type': 'string'}},
                                   'required': ['path'],
                                   'type': 'object'}},
 'win_release_all': {'description': 'Release every held key and mouse button and cancel running plans.',
                     'inputSchema': {'additionalProperties': False, 'properties': {}, 'type': 'object'}},
 'win_window_info': {'description': "Window rect, client rect (origin for space='client'), minimized/foreground state "
                                    'of a process.\n'
                                    'bring_to_front=True restores and focuses it (allowProcesses only).',
                     'inputSchema': {'additionalProperties': False,
                                     'properties': {'bring_to_front': {'default': False, 'type': 'boolean'},
                                                    'process': {'type': 'string'}},
                                     'required': ['process'],
                                     'type': 'object'}},
 'win_write_file': {'description': 'Write a UTF-8 text file on the PC (creates parent folders, overwrites).',
                    'inputSchema': {'additionalProperties': False,
                                    'properties': {'content': {'type': 'string'}, 'path': {'type': 'string'}},
                                    'required': ['path', 'content'],
                                    'type': 'object'}}}
SC_SCHEMAS = {'sc_batch': {'description': 'Run commands in order, stopping at the first error. Each step is {command, params}: an '
                             'engine command id (as list_commands lists them). A step may also name one of these tools '
                             "with that tool's arguments as params, and runs the engine command it stands for: "
                             'set_parameter (parameters.change; `value` or `expression`), list_commands '
                             '(engine.commands, narrowed by its arguments), describe_command (engin',
              'inputSchema': {'additionalProperties': False,
                              'properties': {'coalesce_parameters': {'description': 'Set each run of consecutive plain '
                                                                                    'parameter edits '
                                                                                    '(parameters.change or '
                                                                                    'set_parameter with a name and a '
                                                                                    'value, or changes) together, '
                                                                                    'rebuilding the design once for '
                                                                                    'the run instead of once per edit; '
                                                                                    'a run that is refused goes step '
                                                                                    'by step, naming the refused step. '
                                                                                    'Other steps still see the design '
                                                                                    'up to date. Each step keeps its '
                                                                                    'own result; the run is one undo '
                                                                                    'step (default false)',
                                                                     'type': 'boolean'},
                                             'commands': {'description': 'Steps: [{"command": id, "params": {...}}, '
                                                                         '...]',
                                                          'items': {'properties': {'command': {'type': 'string'},
                                                                                   'params': {'type': 'object'}},
                                                                    'required': ['command'],
                                                                    'type': 'object'},
                                                          'type': 'array'},
                                             'document': {'anyOf': [{'type': 'string'}, {'type': 'integer'}],
                                                          'description': 'Target open tab by `document_id`, `tab_id`, '
                                                                         'file path, or title (default: active tab)'},
                                             'dry_run': {'description': 'Run all steps normally (including '
                                                                        'measure/inspect and `expect`), then '
                                                                        'unconditionally roll back all document, model '
                                                                        'and undo/redo history changes so the session '
                                                                        'is unchanged (`dry_run: true`, `rolled_back: '
                                                                        'true`). Refuses disk-writing/external steps '
                                                                        'such as save and export, layout steps and '
                                                                        '`rollback: false` before anything runs '
                                                                        '(default false)',
                                                         'type': 'boolean'},
                                             'expect': {'additionalProperties': False,
                                                        'description': 'Check the design after the call against the '
                                                                       'numbers you computed: {volume_mm3?, tol? '
                                                                       '(relative, default 0.002), bodies?, bbox?: '
                                                                       '{min: [x,y,z], max: [x,y,z]} (each coordinate '
                                                                       'within 0.05 mm)}. The reply gains '
                                                                       '`expectation`: {ok, measured: {volume_mm3, '
                                                                       'bodies, bbox}, expected, mismatch: ["volume: '
                                                                       'measured X, expected Y (+Z %)", ...]}. A '
                                                                       'mismatch is a tool error that names it first; '
                                                                       'the design is kept as built, so inspect it and '
                                                                       'fix it or carry on',
                                                        'properties': {'bbox': {'additionalProperties': False,
                                                                                'description': 'Bounding box of all '
                                                                                               'bodies together, mm, '
                                                                                               'each coordinate within '
                                                                                               '0.05 mm',
                                                                                'properties': {'max': {'items': {'type': 'number'},
                                                                                                       'maxItems': 3,
                                                                                                       'minItems': 3,
                                                                                                       'type': 'array'},
                                                                                               'min': {'items': {'type': 'number'},
                                                                                                       'maxItems': 3,
                                                                                                       'minItems': 3,
                                                                                                       'type': 'array'}},
                                                                                'required': ['min', 'max'],
                                                                                'type': 'object'},
                                                                       'bodies': {'description': 'Number of bodies',
                                                                                  'type': 'integer'},
                                                                       'tol': {'description': 'Relative tolerance on '
                                                                                              'the volume (default '
                                                                                              '0.002)',
                                                                               'type': 'number'},
                                                                       'volume_mm3': {'description': 'Total volume of '
                                                                                                     'the closed '
                                                                                                     'bodies, mm³',
                                                                                      'type': 'number'}},
                                                        'type': 'object'},
                                             'path': {'description': 'Instead of `commands`: a JSON file holding the '
                                                                     'steps, an array or {"commands": [...]} (as '
                                                                     '`solidcraft-cli run` takes and `solidcraft-cli '
                                                                     'script` writes), read by this server within the '
                                                                     'folders the agent may use; the steps run as if '
                                                                     'they had been sent here',
                                                      'type': 'string'},
                                             'profile': {'description': "Like timings, and each step's `profile`: "
                                                                        '{boolean_ms, tessellate_ms, other_ms}, its '
                                                                        'time in kernel booleans, in tessellation and '
                                                                        'the rest (default false)',
                                                         'type': 'boolean'},
                                             'report': {'description': 'Add `report` to the reply: what the batch '
                                                                       'changed, measured before and after (also with '
                                                                       '`dry_run: true`, where it is built before the '
                                                                       'rollback): `bodies` {added, removed, renamed, '
                                                                       'changed: per body the volume, mass, centre of '
                                                                       'mass, bounding box, area and face count that '
                                                                       'moved by more than a relative 1e-9 (an '
                                                                       'absolute 1e-9 floor), with '
                                                                       '`turned_or_mirrored: true` when volume, area '
                                                                       'and face count are unchanged and the inertia '
                                                                       "tensor's invariants are kept but the tensor or "
                                                                       "the centre of mass seen from the box's middle "
                                                                       'changed: second moments cannot tell a mirror '
                                                                       'from a turn, and a body symmetric under it is '
                                                                       'not caught; material moved inside a body is '
                                                                       'not flagged}, `features` and `joints` '
                                                                       '{`newly_in_error` (conflicts and errors, with '
                                                                       'their reasons), `no_longer_in_error`, '
                                                                       '`reason_changed`}, `changed` and `unavailable` '
                                                                       '(what could not be read). A name made by '
                                                                       'another feature is a removed and an added '
                                                                       'body. Costs one measure and one '
                                                                       '`component.properties` of every body before '
                                                                       'and one after (the second is skipped when the '
                                                                       "design's revision did not move). Without it "
                                                                       'the reply is as before (default false)',
                                                        'type': 'boolean'},
                                             'rollback': {'description': 'Undo completed steps when one fails (default '
                                                                         'true)',
                                                          'type': 'boolean'},
                                             'timings': {'description': 'Add `timings`: [{index, command, ms}] for '
                                                                        'every step run (the failing one included) and '
                                                                        '`total_ms` (default false)',
                                                         'type': 'boolean'},
                                             'verbose': {'description': 'false: a compact reply. Feature steps leave '
                                                                        'out the full body list (created_bodies, '
                                                                        'changed_bodies and removed_bodies stay), '
                                                                        'sketch steps the ids they repeat outside '
                                                                        '`created`, and `created.points` becomes '
                                                                        '`created.point_count` when there are more '
                                                                        'points than the new curves have ends; a '
                                                                        '`created` list of more than 20 ids is left '
                                                                        'out and counted instead (`curve_count` and '
                                                                        'the like); `sketch.inspect` lists every id. '
                                                                        "An export's repeated mesh warnings become one "
                                                                        'line per kind with their count and the worst, '
                                                                        'and `warning_count` then gives how many lines '
                                                                        'there were (it is absent when no two warnings '
                                                                        'were of one kind: use the length of '
                                                                        '`warnings`). `timeline.export_script` with a '
                                                                        '`path` leaves the script out when the reply '
                                                                        "has `bytes` (the file's size); a reply "
                                                                        'without `bytes`, from an older app, keeps the '
                                                                        'script (default true)',
                                                         'type': 'boolean'}},
                              'type': 'object'}},
 'sc_body_topology': {'description': 'The edges (index, midpoint, length, endpoints) and faces (index, name, area, '
                                     'centroid, plane normal, a `point` that lies on the face, and for a cylindrical '
                                     'face its `cylinder`: origin, axis, radius; `surface_type`: plane, cylinder, '
                                     'cone, sphere, torus, spline or other; for a cone, sphere or torus face its '
                                     '`cone` {apex, axis, half_angle_deg}, `sphere` {center, radius} or `torus` '
                                     '{center, axis, majo',
                      'inputSchema': {'additionalProperties': False,
                                      'properties': {'body': {'description': 'Body name, e.g. "Body1"',
                                                              'type': 'string'},
                                                     'document': {'anyOf': [{'type': 'string'}, {'type': 'integer'}],
                                                                  'description': 'Target open tab by `document_id`, '
                                                                                 '`tab_id`, file path, or title '
                                                                                 '(default: active tab)'},
                                                     'edges': {'additionalProperties': False,
                                                               'description': 'Edge length range in mm, inclusive; '
                                                                              'omit faces unless requested',
                                                               'minProperties': 1,
                                                               'properties': {'max_length': {'minimum': 0,
                                                                                             'type': 'number'},
                                                                              'min_length': {'minimum': 0,
                                                                                             'type': 'number'}},
                                                               'type': 'object'},
                                                     'face_normal': {'description': 'Only planar faces with this '
                                                                                    'outward normal [x,y,z]; omit '
                                                                                    'edges unless requested',
                                                                     'items': {'type': 'number'},
                                                                     'maxItems': 3,
                                                                     'minItems': 3,
                                                                     'type': 'array'},
                                                     'faces': {'description': '"all" (default): every edge and face. '
                                                                              '"cylinders": only the cylindrical '
                                                                              'faces, merged, with their extent along '
                                                                              'the axis, and no edges',
                                                               'enum': ['all', 'cylinders'],
                                                               'type': 'string'}},
                                      'required': ['body'],
                                      'type': 'object'}},
 'sc_call_command': {'description': 'Run any SolidCraft command by id (find_commands finds it) with JSON params, '
                                    'exactly as the toolbar does; never opens a dialog. The params are checked against '
                                    "the command's schema first: a mismatch is refused, naming the field, and nothing "
                                    'runs. Lengths are mm; numbers may be expressions ("w / 2", "30 deg"). Feature '
                                    "commands return the feature's id and the bodies it created, changed and removed; "
                                    'sk',
                     'inputSchema': {'additionalProperties': False,
                                     'properties': {'document': {'anyOf': [{'type': 'string'}, {'type': 'integer'}],
                                                                 'description': 'Target open tab by `document_id`, '
                                                                                '`tab_id`, file path, or title '
                                                                                '(default: active tab)'},
                                                    'id': {'description': 'Command id, e.g. "solid.box"',
                                                           'type': 'string'},
                                                    'params': {'description': "The command's parameters",
                                                               'type': 'object'}},
                                     'required': ['id'],
                                     'type': 'object'}},
 'sc_find_commands': {'description': "Search SolidCraft's commands (sketch, solid, surface, sheet metal, assembly "
                                     'joints, parameters, file, view…) by words. Returns the best matches, each {id, '
                                     'label, input, types, doc}: `input` is its parameters as a short signature '
                                     '(`name?` optional, `a|b` the choices, `T[]` a list), `types` spells out each '
                                     'named type once, and `doc` is the start of its parameter notes (`detail: true` '
                                     'for all of them',
                      'inputSchema': {'additionalProperties': False,
                                      'properties': {'detail': {'description': "Each match's full parameter notes "
                                                                               '(default false)',
                                                                'type': 'boolean'},
                                                     'limit': {'description': 'At most this many matches (default 5)',
                                                               'maximum': 25,
                                                               'minimum': 1,
                                                               'type': 'integer'},
                                                     'query': {'description': 'Words to look for in command ids, '
                                                                              'labels and notes, e.g. "fillet", '
                                                                              '"sketch circle", "revolute joint"',
                                                               'type': 'string'}},
                                      'required': ['query'],
                                      'type': 'object'}},
 'sc_inspect_design': {'description': 'The whole design: user parameters (expression, value, errors), the timeline '
                                      '(features with type, suppressed, rolled back, error, warning, timing), bodies '
                                      '(volume, area, centre of mass, bounding box, face/edge/vertex counts), sketches '
                                      '(curves with ids and coordinates, points, constraints, profiles, degrees of '
                                      'freedom, solve status), assembly joints (what each origin is attached to: '
                                      'occurrence, the ',
                       'inputSchema': {'additionalProperties': False,
                                       'properties': {'bodies': {'anyOf': [{'type': 'boolean'}, {'type': 'string'}],
                                                                 'description': 'true (default): every body as '
                                                                                '`measure` says; "names": only the '
                                                                                'body names, nothing measured; false: '
                                                                                'no bodies'},
                                                      'document': {'anyOf': [{'type': 'string'}, {'type': 'integer'}],
                                                                   'description': 'Target open tab by `document_id`, '
                                                                                  '`tab_id`, file path, or title '
                                                                                  '(default: active tab)'},
                                                      'joints': {'anyOf': [{'type': 'boolean'}, {'type': 'string'}],
                                                                 'description': 'Joint definitions as joint.inspect '
                                                                                'gives them, when the design has '
                                                                                'joints: true (every joint, the '
                                                                                'default), "summary" (every joint but '
                                                                                'the rigid joints holding an imported '
                                                                                "assembly's contents, which "
                                                                                '`joint_summary` counts per component) '
                                                                                'or false (none)'},
                                                      'measure': {'description': 'Measure bodies (default true)',
                                                                  'type': 'boolean'},
                                                      'sketches': {'description': 'Full sketch contents (default true; '
                                                                                  'false = summary only)',
                                                                   'type': 'boolean'},
                                                      'timeline': {'anyOf': [{'type': 'boolean'}, {'type': 'string'}],
                                                                   'description': 'true (default): every feature with '
                                                                                  'its state and timing; "summary": '
                                                                                  'each feature as id, name and type, '
                                                                                  'with error, warning, suppressed and '
                                                                                  'rolled_back only when set; false: '
                                                                                  'no timeline'}},
                                       'type': 'object'}},
 'sc_measure': {'description': 'Volume (mm³), surface area (mm²), centre of mass, bounding box and face/edge/vertex '
                               'counts of one body or all bodies, with totals. With `items` (one or two selections, as '
                               "`execute` takes them: faces, edges, vertices, sketch curves, profiles): one item's "
                               "length, area or position, a circle's, arc's or cylinder's `diameter` and `radius` "
                               "(with `circumference`, or an arc's `arc_length` and `angle_deg`)",
                'inputSchema': {'additionalProperties': False,
                                'properties': {'body': {'description': 'Body name (default: all bodies)',
                                                        'type': 'string'},
                                               'document': {'anyOf': [{'type': 'string'}, {'type': 'integer'}],
                                                            'description': 'Target open tab by `document_id`, '
                                                                           '`tab_id`, file path, or title (default: '
                                                                           'active tab)'},
                                               'items': {'description': 'One or two selections to measure instead of '
                                                                        'bodies, e.g. {"type": "face", "body": '
                                                                        '"Body1", "index": 3, "point": [x,y,z]}; or 3 '
                                                                        'to 64 round edges or hole faces with parallel '
                                                                        'axes, for the spacing along a row or round a '
                                                                        'bolt circle (gaps, span, pitch, pitch-circle '
                                                                        'diameter)',
                                                         'items': {'type': 'object'},
                                                         'type': 'array'},
                                               'mode': {'description': 'With within: include boxes that touch or '
                                                                       'overlap (intersects, default), or only boxes '
                                                                       'fully inside',
                                                        'enum': ['intersects', 'inside'],
                                                        'type': 'string'},
                                               'names_only': {'description': "Only each body's name (assembly "
                                                                             'occurrences included) and its '
                                                                             "definition's, without measuring (default "
                                                                             'false)',
                                                              'type': 'boolean'},
                                               'summary': {'description': 'Per body only name, volume_mm3, bbox {min, '
                                                                          'max}, faces and closed, and '
                                                                          'total.volume_mm3 (default false: the full '
                                                                          'reply)',
                                                           'type': 'boolean'},
                                               'within': {'additionalProperties': False,
                                                          'description': 'Filter bodies by their world-coordinate '
                                                                         'bounding box (mm)',
                                                          'properties': {'max': {'items': {'type': 'number'},
                                                                                 'maxItems': 3,
                                                                                 'minItems': 3,
                                                                                 'type': 'array'},
                                                                         'min': {'items': {'type': 'number'},
                                                                                 'maxItems': 3,
                                                                                 'minItems': 3,
                                                                                 'type': 'array'}},
                                                          'required': ['min', 'max'],
                                                          'type': 'object'}},
                                'type': 'object'}},
 'sc_pending': {'description': 'Bridged to the app: the result of a request that was still running when its tool call '
                               'returned (an error starting "still running:"). Waits for it up to 60 s: then its own '
                               'result (or error), or done: false while it still runs (call again). pending: null when '
                               'nothing is running. A request still running was not cancelled (`cancel` cancels it): '
                               "don't send it again; other calls wait for it before they ",
                'inputSchema': {'additionalProperties': False, 'properties': {}, 'type': 'object'}},
 'sc_skill_reference': {'description': "Read a document of SolidCraft's bundled agent skills (solidcraft-modeling, "
                                       'solidcraft-mechanisms, solidcraft-editing, solidcraft-checking, '
                                       'solidcraft-reporting, solidcraft-sheetmetal) from the copy built into '
                                       'SolidCraft. `file` defaults to reference.md, or SKILL.md for skills without '
                                       'reference.md; each skill also has SKILL.md. Unknown skills or files are '
                                       'refused with the available ones.',
                        'inputSchema': {'additionalProperties': False,
                                        'properties': {'file': {'default': 'reference.md',
                                                                'description': 'Document of that skill (defaults to '
                                                                               'reference.md, or SKILL.md when the '
                                                                               'skill has none)',
                                                                'type': 'string'},
                                                       'skill': {'description': 'Skill name, such as '
                                                                                'solidcraft-modeling',
                                                                 'type': 'string'}},
                                        'required': ['skill'],
                                        'type': 'object'}}}
