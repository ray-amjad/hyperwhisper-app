-- Fixed rows for a parity run. Local D1 only; every value is made up.
DELETE FROM sign_in_email_limits; DELETE FROM session; DELETE FROM device_validations; DELETE FROM credit_grants; DELETE FROM credit_balances;
DELETE FROM account_keys; DELETE FROM verification; DELETE FROM account; DELETE FROM blog_posts;
DELETE FROM stt_latency_samples; DELETE FROM stripe_processed_events; DELETE FROM stripe_payment_reviews; DELETE FROM emails; DELETE FROM sent_emails; DELETE FROM user;
INSERT INTO user (id,name,email,email_verified,role) VALUES
 ('00000000-0000-4000-8000-000000000001','Parity User','user@parity.test',1,'user'),
 ('00000000-0000-4000-8000-000000000002','Parity Admin','admin@parity.test',1,'admin');
INSERT INTO account_keys (id,user_id,key,email,status,key_hash,key_hint,created_at) VALUES
 ('00000000-0000-4000-8000-0000000000a1','00000000-0000-4000-8000-000000000001','PARITY-KEY-0001-AAAA-BBBB','user@parity.test','granted','__HASH1__','PARITY-',1790000000000),
 ('00000000-0000-4000-8000-0000000000a2','00000000-0000-4000-8000-000000000001','PARITY-KEY-0002-CCCC-DDDD','user@parity.test','revoked','__HASH2__','PARITY-',1790000000000);
INSERT INTO user (id,name,email,email_verified,role) VALUES
 ('00000000-0000-4000-8000-000000000003','Temporary','temporary@parity.invalid',0,'user');
INSERT INTO account_keys (id,user_id,key,email,status,key_hash,key_hint,created_at,expires_at) VALUES
 ('00000000-0000-4000-8000-0000000000a3','00000000-0000-4000-8000-000000000003','HW-PARITY-TEMPORARY','temporary@parity.invalid','granted','__HASH3__','HW-PAR',1790000000000,4000000000000);
INSERT INTO credit_balances (id,user_id,balance) VALUES ('00000000-0000-4000-8000-0000000000b1','00000000-0000-4000-8000-000000000001',1234500);
INSERT INTO credit_grants (id,user_id,source_type,source_id,original_amount,remaining_amount,created_at) VALUES
 ('00000000-0000-4000-8000-0000000000c1','00000000-0000-4000-8000-000000000001','purchase','parity-1',2000000,1234500,1790000000000);
INSERT INTO session (id,expires_at,token,user_id,sign_in_method) VALUES
 ('00000000-0000-4000-8000-0000000000d1',4000000000000,'parity-user-token-000000000000000','00000000-0000-4000-8000-000000000001','email'),
 ('00000000-0000-4000-8000-0000000000d2',4000000000000,'parity-admin-token-00000000000000','00000000-0000-4000-8000-000000000002','email');
INSERT INTO blog_posts (id,external_id,slug,title,description,content_markdown,content_html,tags,published_at,updated_at) VALUES
 ('00000000-0000-4000-8000-0000000000e1','parity-1','parity-stored-post','A stored post & its "title"','Stored description','# x','<h2>Heading</h2><p>Body with <a href="https://example.com">a link</a> &amp; <strong>bold</strong>.</p><table><tr><td>1</td></tr></table><p><img src="https://example.com/a.png" alt="A"></p>','["dictation","mac"]',1790000000000,1790500000000);
WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<40)
INSERT INTO stt_latency_samples (id,provider,model,fly_region,audio_seconds,duration_bucket,latency_ms,ok,attempt)
 SELECT 'lat-'||p||'-'||i,p,NULL,'iad',5,'short',CASE p WHEN 'groq' THEN 400 ELSE 900 END,1,1 FROM n,(SELECT 'groq' p UNION SELECT 'deepgram');
